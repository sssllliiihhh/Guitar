// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace FretRun.Audio.Linux;

/// <summary>
/// Allocation-free PCM sample format helpers for Linux ALSA hardware formats
/// (FLOAT_LE, S32_LE, S24_3LE, S24_LE, S16_LE).
/// Pure managed code so it can be unit-tested on any operating system.
/// </summary>
internal static class AlsaPcmFormatHelper
{
    // snd_pcm_format_t (<alsa/pcm.h>)
    internal const int FormatS16Le = 2;
    internal const int FormatS24Le = 6;    // 24-bit signed in low 3 bytes of 32-bit word
    internal const int FormatS32Le = 10;
    internal const int FormatFloatLe = 14;
    internal const int FormatS24_3Le = 32; // 24-bit signed packed in 3 bytes

    internal static readonly int[] PreferredFormats =
    [
        FormatFloatLe,
        FormatS32Le,
        FormatS24_3Le,
        FormatS24Le,
        FormatS16Le
    ];

    internal static int GetBytesPerSample(int alsaFormat) => alsaFormat switch
    {
        FormatFloatLe => 4,
        FormatS32Le => 4,
        FormatS24Le => 4,
        FormatS24_3Le => 3,
        FormatS16Le => 2,
        _ => throw new NotSupportedException($"Unsupported ALSA PCM format: {alsaFormat}")
    };

    /// <summary>
    /// Decodes a single selected channel from interleaved ALSA capture bytes into mono float32 samples.
    /// RT-SAFE: zero heap allocations.
    /// </summary>
    internal static int DecodeSelectedChannel(
        ReadOnlySpan<byte> rawBytes,
        int frames,
        int channels,
        int selectedChannel,
        int alsaFormat,
        Span<float> monoDest)
    {
        if (frames <= 0 || channels <= 0 || monoDest.IsEmpty)
        {
            return 0;
        }

        int bps = GetBytesPerSample(alsaFormat);
        int frameBytes = channels * bps;
        int maxFrames = Math.Min(Math.Min(frames, monoDest.Length), rawBytes.Length / frameBytes);
        int ch = Math.Clamp(selectedChannel, 0, channels - 1);

        switch (alsaFormat)
        {
            case FormatFloatLe:
            {
                var floats = MemoryMarshal.Cast<byte, float>(rawBytes[..(maxFrames * frameBytes)]);
                for (int i = 0; i < maxFrames; i++)
                {
                    monoDest[i] = floats[i * channels + ch];
                }

                return maxFrames;
            }
            case FormatS32Le:
            {
                const float inv32 = 1f / 2147483648f;
                int chOffset = ch * 4;
                for (int i = 0; i < maxFrames; i++)
                {
                    int sample = BinaryPrimitives.ReadInt32LittleEndian(rawBytes.Slice(i * frameBytes + chOffset, 4));
                    monoDest[i] = sample * inv32;
                }

                return maxFrames;
            }
            case FormatS24Le:
            {
                const float inv24 = 1f / 8388608f;
                int chOffset = ch * 4;
                for (int i = 0; i < maxFrames; i++)
                {
                    int raw = BinaryPrimitives.ReadInt32LittleEndian(rawBytes.Slice(i * frameBytes + chOffset, 4));
                    int signed24 = (raw << 8) >> 8;
                    monoDest[i] = signed24 * inv24;
                }

                return maxFrames;
            }
            case FormatS24_3Le:
            {
                const float inv24 = 1f / 8388608f;
                int chOffset = ch * 3;
                for (int i = 0; i < maxFrames; i++)
                {
                    int offset = i * frameBytes + chOffset;
                    int sample = (rawBytes[offset] << 8) | (rawBytes[offset + 1] << 16) | (rawBytes[offset + 2] << 24);
                    monoDest[i] = (sample >> 8) * inv24;
                }

                return maxFrames;
            }
            case FormatS16Le:
            {
                const float inv16 = 1f / 32768f;
                int chOffset = ch * 2;
                for (int i = 0; i < maxFrames; i++)
                {
                    short sample = BinaryPrimitives.ReadInt16LittleEndian(rawBytes.Slice(i * frameBytes + chOffset, 2));
                    monoDest[i] = sample * inv16;
                }

                return maxFrames;
            }
            default:
                return 0;
        }
    }

    /// <summary>
    /// Encodes interleaved stereo float32 samples into ALSA playback bytes with clamping to [-1, 1].
    /// Supports mono (downmixes L+R), stereo, or multi-channel hardware outputs (fills extra channels with 0).
    /// RT-SAFE: zero heap allocations.
    /// </summary>
    internal static int EncodeStereoInterleaved(
        ReadOnlySpan<float> stereoFloats,
        int frames,
        int outputChannels,
        int alsaFormat,
        Span<byte> rawDest)
    {
        if (frames <= 0 || outputChannels <= 0 || rawDest.IsEmpty)
        {
            return 0;
        }

        int bps = GetBytesPerSample(alsaFormat);
        int frameBytes = outputChannels * bps;
        int maxFrames = Math.Min(Math.Min(frames, stereoFloats.Length / 2), rawDest.Length / frameBytes);
        if (maxFrames <= 0)
        {
            return 0;
        }

        if (outputChannels > 2)
        {
            rawDest[..(maxFrames * frameBytes)].Clear();
        }

        switch (alsaFormat)
        {
            case FormatFloatLe:
            {
                var outFloats = MemoryMarshal.Cast<byte, float>(rawDest[..(maxFrames * frameBytes)]);
                if (outputChannels == 2)
                {
                    stereoFloats[..(maxFrames * 2)].CopyTo(outFloats);
                }
                else if (outputChannels == 1)
                {
                    for (int i = 0; i < maxFrames; i++)
                    {
                        outFloats[i] = 0.5f * (stereoFloats[i * 2] + stereoFloats[i * 2 + 1]);
                    }
                }
                else
                {
                    for (int i = 0; i < maxFrames; i++)
                    {
                        outFloats[i * outputChannels] = stereoFloats[i * 2];
                        outFloats[i * outputChannels + 1] = stereoFloats[i * 2 + 1];
                    }
                }

                return maxFrames;
            }
            case FormatS32Le:
            {
                for (int i = 0; i < maxFrames; i++)
                {
                    int baseOff = i * frameBytes;
                    if (outputChannels == 1)
                    {
                        float mono = Math.Clamp(0.5f * (stereoFloats[i * 2] + stereoFloats[i * 2 + 1]), -1f, 1f);
                        int val = (int)Math.Clamp(Math.Round(mono * 2147483647.0), int.MinValue, int.MaxValue);
                        BinaryPrimitives.WriteInt32LittleEndian(rawDest.Slice(baseOff, 4), val);
                    }
                    else
                    {
                        float l = Math.Clamp(stereoFloats[i * 2], -1f, 1f);
                        float r = Math.Clamp(stereoFloats[i * 2 + 1], -1f, 1f);
                        int vl = (int)Math.Clamp(Math.Round(l * 2147483647.0), int.MinValue, int.MaxValue);
                        int vr = (int)Math.Clamp(Math.Round(r * 2147483647.0), int.MinValue, int.MaxValue);
                        BinaryPrimitives.WriteInt32LittleEndian(rawDest.Slice(baseOff, 4), vl);
                        BinaryPrimitives.WriteInt32LittleEndian(rawDest.Slice(baseOff + 4, 4), vr);
                    }
                }

                return maxFrames;
            }
            case FormatS24Le:
            {
                for (int i = 0; i < maxFrames; i++)
                {
                    int baseOff = i * frameBytes;
                    if (outputChannels == 1)
                    {
                        float mono = Math.Clamp(0.5f * (stereoFloats[i * 2] + stereoFloats[i * 2 + 1]), -1f, 1f);
                        int val = Math.Clamp((int)MathF.Round(mono * 8388607f), -8388608, 8388607);
                        BinaryPrimitives.WriteInt32LittleEndian(rawDest.Slice(baseOff, 4), val);
                    }
                    else
                    {
                        float l = Math.Clamp(stereoFloats[i * 2], -1f, 1f);
                        float r = Math.Clamp(stereoFloats[i * 2 + 1], -1f, 1f);
                        int vl = Math.Clamp((int)MathF.Round(l * 8388607f), -8388608, 8388607);
                        int vr = Math.Clamp((int)MathF.Round(r * 8388607f), -8388608, 8388607);
                        BinaryPrimitives.WriteInt32LittleEndian(rawDest.Slice(baseOff, 4), vl);
                        BinaryPrimitives.WriteInt32LittleEndian(rawDest.Slice(baseOff + 4, 4), vr);
                    }
                }

                return maxFrames;
            }
            case FormatS24_3Le:
            {
                for (int i = 0; i < maxFrames; i++)
                {
                    int baseOff = i * frameBytes;
                    if (outputChannels == 1)
                    {
                        float mono = Math.Clamp(0.5f * (stereoFloats[i * 2] + stereoFloats[i * 2 + 1]), -1f, 1f);
                        int val = Math.Clamp((int)MathF.Round(mono * 8388607f), -8388608, 8388607);
                        rawDest[baseOff] = (byte)(val & 0xFF);
                        rawDest[baseOff + 1] = (byte)((val >> 8) & 0xFF);
                        rawDest[baseOff + 2] = (byte)((val >> 16) & 0xFF);
                    }
                    else
                    {
                        float l = Math.Clamp(stereoFloats[i * 2], -1f, 1f);
                        float r = Math.Clamp(stereoFloats[i * 2 + 1], -1f, 1f);
                        int vl = Math.Clamp((int)MathF.Round(l * 8388607f), -8388608, 8388607);
                        int vr = Math.Clamp((int)MathF.Round(r * 8388607f), -8388608, 8388607);
                        rawDest[baseOff] = (byte)(vl & 0xFF);
                        rawDest[baseOff + 1] = (byte)((vl >> 8) & 0xFF);
                        rawDest[baseOff + 2] = (byte)((vl >> 16) & 0xFF);
                        rawDest[baseOff + 3] = (byte)(vr & 0xFF);
                        rawDest[baseOff + 4] = (byte)((vr >> 8) & 0xFF);
                        rawDest[baseOff + 5] = (byte)((vr >> 16) & 0xFF);
                    }
                }

                return maxFrames;
            }
            case FormatS16Le:
            {
                for (int i = 0; i < maxFrames; i++)
                {
                    int baseOff = i * frameBytes;
                    if (outputChannels == 1)
                    {
                        float mono = Math.Clamp(0.5f * (stereoFloats[i * 2] + stereoFloats[i * 2 + 1]), -1f, 1f);
                        short val = (short)Math.Clamp((int)MathF.Round(mono * 32767f), short.MinValue, short.MaxValue);
                        BinaryPrimitives.WriteInt16LittleEndian(rawDest.Slice(baseOff, 2), val);
                    }
                    else
                    {
                        float l = Math.Clamp(stereoFloats[i * 2], -1f, 1f);
                        float r = Math.Clamp(stereoFloats[i * 2 + 1], -1f, 1f);
                        short vl = (short)Math.Clamp((int)MathF.Round(l * 32767f), short.MinValue, short.MaxValue);
                        short vr = (short)Math.Clamp((int)MathF.Round(r * 32767f), short.MinValue, short.MaxValue);
                        BinaryPrimitives.WriteInt16LittleEndian(rawDest.Slice(baseOff, 2), vl);
                        BinaryPrimitives.WriteInt16LittleEndian(rawDest.Slice(baseOff + 2, 2), vr);
                    }
                }

                return maxFrames;
            }
            default:
                return 0;
        }
    }
}
