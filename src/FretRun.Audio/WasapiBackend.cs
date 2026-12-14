// SPDX-License-Identifier: GPL-3.0-or-later

#pragma warning disable CS0618 // NAudio 3.3 marks legacy WasapiCapture/WasapiOut obsolete in favor of WasapiRecorderBuilder/WasapiPlayerBuilder

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FretRun.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace FretRun.Audio;

/// <summary>
/// Windows WASAPI audio backend supporting Shared and Exclusive modes via NAudio.
/// Audio callback path is allocation-free: capture pushes selected channel into a pre-allocated
/// lock-free ring buffer; render drains it and invokes IAudioProcessor.Process.
/// </summary>
public sealed class WasapiBackend : IAudioBackend
{
    private readonly bool _exclusive;
    private WasapiCapture? _capture;
    private WasapiOut? _playback;
    private int _sampleRate = 48000;
    private double _reportedLatencyMs = 10.0;
    private volatile bool _isRunning;

    // Pre-allocated RT buffers (no allocations inside audio callbacks).
    private readonly float[] _captureRing = new float[65536];
    private const int RingMask = 65535;
    private int _ringWrite;
    private int _ringRead;
    private readonly float[] _captureTemp = new float[16384];
    private int _selectedInputChannel;
    private int _captureChannels = 1;
    private WaveFormat? _captureFormat;

    public WasapiBackend(bool exclusive = false)
    {
        _exclusive = exclusive;
    }

    public AudioBackendType BackendType => _exclusive ? AudioBackendType.WasapiExclusive : AudioBackendType.WasapiShared;
    public int SampleRate => _sampleRate;
    public double ReportedLatencyMs => _reportedLatencyMs;
    public bool IsRunning => _isRunning;

    public IReadOnlyList<AudioDeviceInfo> ListDevices()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var devices = new List<AudioDeviceInfo>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = null;
            try
            {
                using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
                defaultId = def.ID;
            }
            catch
            {
                // No default capture device available.
            }

            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                try
                {
                    int channels = 2;
                    int sampleRate = 48000;
                    try
                    {
                        var fmt = dev.AudioClient.MixFormat;
                        channels = Math.Max(1, fmt.Channels);
                        sampleRate = fmt.SampleRate > 0 ? fmt.SampleRate : 48000;
                    }
                    catch
                    {
                        // Keep the device listed even if MixFormat cannot be queried right now
                        // (e.g. device temporarily held in exclusive mode by another app).
                    }

                    devices.Add(new AudioDeviceInfo(
                        dev.ID,
                        dev.FriendlyName,
                        BackendType,
                        channels,
                        2,
                        sampleRate,
                        dev.ID == defaultId));
                }
                catch
                {
                    // Skip inaccessible endpoints.
                }
                finally
                {
                    dev.Dispose();
                }
            }
        }
        catch
        {
            // Headless Windows runners may have no audio service.
        }

        return devices;
    }

    public void Start(AudioConfig config, IAudioProcessor processor)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WASAPI backend is only supported on Windows.");
        }

        Stop();

        using var enumerator = new MMDeviceEnumerator();
        MMDevice captureDevice = ResolveCaptureDevice(enumerator, config.DeviceId);

        int latencyMs = Math.Clamp((int)Math.Ceiling(config.BufferFrames * 1000.0 / Math.Max(8000, config.SampleRate)), 4, 40);
        var shareMode = _exclusive ? AudioClientShareMode.Exclusive : AudioClientShareMode.Shared;

        _capture = new WasapiCapture(captureDevice, useEventSync: true, audioBufferMillisecondsLength: latencyMs)
        {
            ShareMode = shareMode
        };

        if (_exclusive)
        {
            var exclusiveFormat = FindSupportedExclusiveFormat(captureDevice, _capture.WaveFormat, config.SampleRate);
            if (exclusiveFormat is not null)
            {
                _capture.WaveFormat = exclusiveFormat;
            }
            else
            {
                _capture.ShareMode = AudioClientShareMode.Shared;
            }
        }

        _captureFormat = _capture.WaveFormat;
        _sampleRate = _captureFormat.SampleRate;
        _captureChannels = Math.Max(1, _captureFormat.Channels);
        _selectedInputChannel = Math.Clamp(config.InputChannel, 0, _captureChannels - 1);
        _reportedLatencyMs = latencyMs;
        Volatile.Write(ref _ringWrite, 0);
        Volatile.Write(ref _ringRead, 0);

        _capture.DataAvailable += OnCaptureDataAvailable;

        // Try to open playback for backing track + metronome; if no output endpoint exists,
        // fall back to driving processor directly from capture callback.
        try
        {
            var renderDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var provider = new RtBridgeSampleProvider(this, processor, _sampleRate);
            _playback = new WasapiOut(renderDevice, AudioClientShareMode.Shared, useEventSync: true, latency: Math.Max(10, latencyMs));
            _playback.Init(provider);
            _playback.Play();
        }
        catch
        {
            // Capture-only fallback if no render device is present.
            if (OperatingSystem.IsWindows())
            {
                _playback?.Dispose();
            }

            _playback = null;
            _captureOnlyProcessor = processor;
        }

        _isRunning = true;
        _capture.StartRecording();
    }

    private IAudioProcessor? _captureOnlyProcessor;
    private long _captureOnlySamplePos;
    private readonly float[] _captureOnlyOut = new float[16384];

    // RT-SAFE: zero allocations, zero locks.
    [SupportedOSPlatform("windows")]
    private void OnCaptureDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || _captureFormat is null)
        {
            return;
        }

        int frames = DecodeSelectedChannel(e.Buffer, e.BytesRecorded, _captureFormat, _selectedInputChannel, _captureTemp);
        if (frames <= 0)
        {
            return;
        }

        if (_captureOnlyProcessor is not null)
        {
            int outCount = Math.Min(frames * 2, _captureOnlyOut.Length);
            _captureOnlyOut.AsSpan(0, outCount).Clear();
            _captureOnlyProcessor.Process(_captureTemp.AsSpan(0, frames), _captureOnlyOut.AsSpan(0, outCount), _captureOnlySamplePos);
            _captureOnlySamplePos += frames;
            return;
        }

        WriteRing(_captureTemp.AsSpan(0, frames));
    }

    private static readonly Guid IeeeFloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");

    [SupportedOSPlatform("windows")]
    private static MMDevice ResolveCaptureDevice(MMDeviceEnumerator enumerator, string? deviceId)
    {
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            try
            {
                var dev = enumerator.GetDevice(deviceId);
                if (dev.DataFlow == DataFlow.Capture && dev.State == DeviceState.Active)
                {
                    return dev;
                }

                dev.Dispose();
            }
            catch
            {
                // Device ID may belong to another backend (e.g. ASIO) or an unplugged USB port.
            }
        }

        return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
    }

    [SupportedOSPlatform("windows")]
    private static WaveFormat? FindSupportedExclusiveFormat(MMDevice device, WaveFormat mixFormat, int requestedSampleRate)
    {
        int mixRate = mixFormat.SampleRate > 0 ? mixFormat.SampleRate : 48000;
        int mixChannels = Math.Max(1, mixFormat.Channels);
        int[] rates = requestedSampleRate > 0 && requestedSampleRate != mixRate
            ? [requestedSampleRate, mixRate, 48000, 44100]
            : [mixRate, 48000, 44100];
        int[] channelCounts = mixChannels == 2 ? [2, 1] : [mixChannels, 2, 1];

        foreach (int sr in rates)
        {
            foreach (int ch in channelCounts)
            {
                WaveFormat[] candidates =
                [
                    new WaveFormat(sr, 24, ch),
                    new WaveFormat(sr, 16, ch),
                    WaveFormat.CreateIeeeFloatWaveFormat(sr, ch)
                ];

                foreach (var candidate in candidates)
                {
                    try
                    {
                        if (device.AudioClient.IsFormatSupported(AudioClientShareMode.Exclusive, candidate))
                        {
                            return candidate;
                        }
                    }
                    catch
                    {
                        // Try next format.
                    }
                }
            }
        }

        return null;
    }

    private static int DecodeSelectedChannel(byte[] buffer, int bytesRecorded, WaveFormat fmt, int channel, float[] dest)
    {
        int chCount = Math.Max(1, fmt.Channels);
        int ch = Math.Clamp(channel, 0, chCount - 1);

        bool isFloat = fmt.Encoding == WaveFormatEncoding.IeeeFloat
            || (fmt is WaveFormatExtensible ext && ext.SubFormat == IeeeFloatSubFormat);

        if (isFloat && fmt.BitsPerSample == 32)
        {
            var floats = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, bytesRecorded));
            int frames = Math.Min(floats.Length / chCount, dest.Length);
            for (int i = 0; i < frames; i++)
            {
                dest[i] = floats[i * chCount + ch];
            }

            return frames;
        }

        if (fmt.BitsPerSample == 32)
        {
            var ints = MemoryMarshal.Cast<byte, int>(buffer.AsSpan(0, bytesRecorded));
            int frames = Math.Min(ints.Length / chCount, dest.Length);
            const float inv32 = 1f / 2147483648f;
            for (int i = 0; i < frames; i++)
            {
                dest[i] = ints[i * chCount + ch] * inv32;
            }

            return frames;
        }

        if (fmt.BitsPerSample == 16)
        {
            var shorts = MemoryMarshal.Cast<byte, short>(buffer.AsSpan(0, bytesRecorded));
            int frames = Math.Min(shorts.Length / chCount, dest.Length);
            const float inv16 = 1f / 32768f;
            for (int i = 0; i < frames; i++)
            {
                dest[i] = shorts[i * chCount + ch] * inv16;
            }

            return frames;
        }

        if (fmt.BitsPerSample == 24)
        {
            int frameBytes = chCount * 3;
            int frames = Math.Min(bytesRecorded / frameBytes, dest.Length);
            const float inv24 = 1f / 8388608f;
            for (int i = 0; i < frames; i++)
            {
                int offset = i * frameBytes + ch * 3;
                int sample = (buffer[offset] << 8) | (buffer[offset + 1] << 16) | (buffer[offset + 2] << 24);
                dest[i] = (sample >> 8) * inv24;
            }

            return frames;
        }

        return 0;
    }

    private void WriteRing(ReadOnlySpan<float> src)
    {
        int w = Volatile.Read(ref _ringWrite);
        int r = Volatile.Read(ref _ringRead);
        int free = (r - w - 1) & RingMask;
        int count = Math.Min(src.Length, free);
        for (int i = 0; i < count; i++)
        {
            _captureRing[(w + i) & RingMask] = src[i];
        }

        Volatile.Write(ref _ringWrite, (w + count) & RingMask);
    }

    private int ReadRing(Span<float> dst)
    {
        int w = Volatile.Read(ref _ringWrite);
        int r = Volatile.Read(ref _ringRead);
        int avail = (w - r) & RingMask;
        int count = Math.Min(dst.Length, avail);
        for (int i = 0; i < count; i++)
        {
            dst[i] = _captureRing[(r + i) & RingMask];
        }

        Volatile.Write(ref _ringRead, (r + count) & RingMask);
        return count;
    }

    public void Stop()
    {
        _isRunning = false;
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        if (_capture is not null)
        {
            _capture.DataAvailable -= OnCaptureDataAvailable;
            try { _capture.StopRecording(); } catch { }
            _capture.Dispose();
            _capture = null;
        }

        if (_playback is not null)
        {
            try { _playback.Stop(); } catch { }
            _playback.Dispose();
            _playback = null;
        }

        _captureOnlyProcessor = null;
        _captureOnlySamplePos = 0;
    }

    public void Dispose() => Stop();

    private sealed class RtBridgeSampleProvider : ISampleProvider
    {
        private readonly WasapiBackend _owner;
        private readonly IAudioProcessor _processor;
        private readonly float[] _inScratch = new float[8192];
        private long _samplePos;

        public RtBridgeSampleProvider(WasapiBackend owner, IAudioProcessor processor, int sampleRate)
        {
            _owner = owner;
            _processor = processor;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);
        }

        public WaveFormat WaveFormat { get; }

        // RT-SAFE: zero heap allocations.
        public int Read(Span<float> buffer)
        {
            int frames = Math.Min(buffer.Length / 2, _inScratch.Length);
            var inSpan = _inScratch.AsSpan(0, frames);
            int read = _owner.ReadRing(inSpan);
            if (read < frames)
            {
                inSpan.Slice(read).Clear();
            }

            var outSpan = buffer[..(frames * 2)];
            outSpan.Clear();
            _processor.Process(inSpan, outSpan, _samplePos);
            _samplePos += frames;
            return frames * 2;
        }

        public int Read(float[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    }
}
