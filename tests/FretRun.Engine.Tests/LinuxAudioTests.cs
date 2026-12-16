// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FretRun.Audio;
using FretRun.Audio.Linux;
using FretRun.Core;
using Xunit;

namespace FretRun.Engine.Tests;

public sealed class LinuxAudioTests
{
    private sealed class DummyProcessor : IAudioProcessor
    {
        public void Process(ReadOnlySpan<float> input, Span<float> output, long samplePos) => output.Clear();
    }

    [Theory]
    [InlineData(AlsaPcmFormatHelper.FormatFloatLe, 1e-6f)]
    [InlineData(AlsaPcmFormatHelper.FormatS32Le, 1e-5f)]
    [InlineData(AlsaPcmFormatHelper.FormatS24_3Le, 1e-4f)]
    [InlineData(AlsaPcmFormatHelper.FormatS24Le, 1e-4f)]
    [InlineData(AlsaPcmFormatHelper.FormatS16Le, 2e-4f)]
    public void AlsaPcmFormatHelper_RoundTripsStereoAndMultiChannelWithoutAllocations(int format, float tolerance)
    {
        const int frames = 64;
        const int channels = 4;
        float[] stereoIn = new float[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            stereoIn[i * 2] = MathF.Sin(i * 0.23f) * 0.85f;
            stereoIn[i * 2 + 1] = MathF.Cos(i * 0.17f) * 0.75f;
        }

        int bps = AlsaPcmFormatHelper.GetBytesPerSample(format);
        byte[] encoded = new byte[frames * channels * bps];
        float[] decodedL = new float[frames];
        float[] decodedR = new float[frames];
        float[] decodedCh2 = new float[frames];

        // Warm up JIT before measuring allocations.
        AlsaPcmFormatHelper.EncodeStereoInterleaved(stereoIn, frames, channels, format, encoded);
        AlsaPcmFormatHelper.DecodeSelectedChannel(encoded, frames, channels, 0, format, decodedL);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        int encFrames = AlsaPcmFormatHelper.EncodeStereoInterleaved(stereoIn, frames, channels, format, encoded);
        int decL = AlsaPcmFormatHelper.DecodeSelectedChannel(encoded, frames, channels, 0, format, decodedL);
        int decR = AlsaPcmFormatHelper.DecodeSelectedChannel(encoded, frames, channels, 1, format, decodedR);
        int dec2 = AlsaPcmFormatHelper.DecodeSelectedChannel(encoded, frames, channels, 2, format, decodedCh2);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        Assert.Equal(0, allocated);
        Assert.Equal(frames, encFrames);
        Assert.Equal(frames, decL);
        Assert.Equal(frames, decR);
        Assert.Equal(frames, dec2);

        for (int i = 0; i < frames; i++)
        {
            Assert.InRange(MathF.Abs(decodedL[i] - stereoIn[i * 2]), 0f, tolerance);
            Assert.InRange(MathF.Abs(decodedR[i] - stereoIn[i * 2 + 1]), 0f, tolerance);
            Assert.Equal(0f, decodedCh2[i]);
        }
    }

    [Theory]
    [InlineData(AlsaPcmFormatHelper.FormatS32Le)]
    [InlineData(AlsaPcmFormatHelper.FormatS24_3Le)]
    [InlineData(AlsaPcmFormatHelper.FormatS24Le)]
    [InlineData(AlsaPcmFormatHelper.FormatS16Le)]
    public void AlsaPcmFormatHelper_ClampsOverdrivenSamplesWithoutWraparound(int format)
    {
        float[] overdriven = [2.5f, -3.0f, 1.0f, -1.0f];
        int bps = AlsaPcmFormatHelper.GetBytesPerSample(format);
        byte[] raw = new byte[2 * 2 * bps];
        float[] ch0 = new float[2];
        float[] ch1 = new float[2];

        AlsaPcmFormatHelper.EncodeStereoInterleaved(overdriven, 2, 2, format, raw);
        AlsaPcmFormatHelper.DecodeSelectedChannel(raw, 2, 2, 0, format, ch0);
        AlsaPcmFormatHelper.DecodeSelectedChannel(raw, 2, 2, 1, format, ch1);

        Assert.True(ch0[0] > 0.99f && ch0[0] <= 1.0f, $"Positive clip wrapped: {ch0[0]}");
        Assert.True(ch1[0] < -0.99f && ch1[0] >= -1.0f, $"Negative clip wrapped: {ch1[0]}");
    }

    [Fact]
    public void PulseAudioNative_StructLayoutsMatchLinuxCAbi()
    {
        // Verify exact C ABI field offsets for LP64 (x86_64 / arm64) and ILP32.
        int ptrSize = IntPtr.Size;

        Assert.Equal(0, (int)Marshal.OffsetOf<PulseAudioNative.PaSampleSpec>(nameof(PulseAudioNative.PaSampleSpec.Format)));
        Assert.Equal(4, (int)Marshal.OffsetOf<PulseAudioNative.PaSampleSpec>(nameof(PulseAudioNative.PaSampleSpec.Rate)));
        Assert.Equal(8, (int)Marshal.OffsetOf<PulseAudioNative.PaSampleSpec>(nameof(PulseAudioNative.PaSampleSpec.Channels)));
        Assert.Equal(12, Marshal.SizeOf<PulseAudioNative.PaSampleSpec>());

        Assert.Equal(20, Marshal.SizeOf<PulseAudioNative.PaBufferAttr>());

        Assert.Equal(0, (int)Marshal.OffsetOf<PulseAudioNative.PaSourceInfoPrefix>(nameof(PulseAudioNative.PaSourceInfoPrefix.Name)));
        Assert.Equal(ptrSize, (int)Marshal.OffsetOf<PulseAudioNative.PaSourceInfoPrefix>(nameof(PulseAudioNative.PaSourceInfoPrefix.Index)));
        Assert.Equal(ptrSize * 2, (int)Marshal.OffsetOf<PulseAudioNative.PaSourceInfoPrefix>(nameof(PulseAudioNative.PaSourceInfoPrefix.Description)));
        Assert.Equal(ptrSize * 3, (int)Marshal.OffsetOf<PulseAudioNative.PaSourceInfoPrefix>(nameof(PulseAudioNative.PaSourceInfoPrefix.SampleSpec)));

        Assert.Equal(ptrSize * 4, (int)Marshal.OffsetOf<PulseAudioNative.PaServerInfoPrefix>(nameof(PulseAudioNative.PaServerInfoPrefix.SampleSpec)));
        int afterSampleSpec = ptrSize == 8 ? 48 : 28;
        Assert.Equal(afterSampleSpec, (int)Marshal.OffsetOf<PulseAudioNative.PaServerInfoPrefix>(nameof(PulseAudioNative.PaServerInfoPrefix.DefaultSinkName)));
        Assert.Equal(afterSampleSpec + ptrSize, (int)Marshal.OffsetOf<PulseAudioNative.PaServerInfoPrefix>(nameof(PulseAudioNative.PaServerInfoPrefix.DefaultSourceName)));
    }

    [Fact]
    public void AlsaNative_FiltersUsefulCaptureDevicesAndFormatsLabels()
    {
        Assert.True(AlsaNative.IsUsefulCapturePcmName("default"));
        Assert.True(AlsaNative.IsUsefulCapturePcmName("pipewire"));
        Assert.True(AlsaNative.IsUsefulCapturePcmName("plughw:CARD=USB,DEV=0"));
        Assert.True(AlsaNative.IsUsefulCapturePcmName("hw:CARD=Scarlett,DEV=0"));

        Assert.False(AlsaNative.IsUsefulCapturePcmName("null"));
        Assert.False(AlsaNative.IsUsefulCapturePcmName("surround51:CARD=PCH,DEV=0"));
        Assert.False(AlsaNative.IsUsefulCapturePcmName("hdmi:CARD=NVidia,DEV=0"));
        Assert.False(AlsaNative.IsUsefulCapturePcmName("iec958:CARD=PCH,DEV=0"));

        Assert.Equal(
            "Scarlett 2i2 USB — Direct hardware device [plughw:CARD=USB,DEV=0]",
            AlsaNative.FormatDeviceLabel("plughw:CARD=USB,DEV=0", "Scarlett 2i2 USB\nDirect hardware device"));
    }

    [Fact]
    public void AudioBackendFactory_CreatesLinuxBackendsAndRespectsPlatformGuards()
    {
        Assert.Contains(AudioBackendDefaults.DefaultLiveBackend, AudioBackendDefaults.SupportedLiveBackends);

        using var pulse = AudioBackendFactory.Create(AudioBackendType.PulseAudio);
        using var alsa = AudioBackendFactory.Create(AudioBackendType.Alsa);

        Assert.Equal(AudioBackendType.PulseAudio, pulse.BackendType);
        Assert.Equal(AudioBackendType.Alsa, alsa.BackendType);

        // Device discovery must never throw regardless of OS or headless audio environment.
        _ = pulse.ListDevices();
        _ = alsa.ListDevices();

        if (!OperatingSystem.IsLinux())
        {
            Assert.Empty(pulse.ListDevices());
            Assert.Empty(alsa.ListDevices());
            Assert.Throws<PlatformNotSupportedException>(() => pulse.Start(new AudioConfig(AudioBackendType.PulseAudio), new DummyProcessor()));
            Assert.Throws<PlatformNotSupportedException>(() => alsa.Start(new AudioConfig(AudioBackendType.Alsa), new DummyProcessor()));
        }
    }
}
