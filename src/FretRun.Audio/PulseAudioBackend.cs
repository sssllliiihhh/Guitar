// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FretRun.Audio.Linux;
using FretRun.Core;

namespace FretRun.Audio;

/// <summary>
/// Linux PulseAudio / PipeWire (via pipewire-pulse) full-duplex audio backend.
/// Capture thread reads selected input channel into a pre-allocated lock-free ring buffer;
/// playback thread drains it, runs IAudioProcessor.Process (zero allocations), and writes stereo output.
/// </summary>
public sealed class PulseAudioBackend : IAudioBackend
{
    private const int RingSize = 65536;
    private const int RingMask = RingSize - 1;

    private readonly float[] _captureRing = new float[RingSize];
    private int _ringWrite;
    private int _ringRead;

    private volatile bool _isRunning;
    private volatile bool _stopRequested;
    private int _sampleRate = 48000;
    private double _reportedLatencyMs = 10.0;

    private Thread? _captureThread;
    private Thread? _playbackThread;

    public AudioBackendType BackendType => AudioBackendType.PulseAudio;
    public int SampleRate => _sampleRate;
    public double ReportedLatencyMs => _reportedLatencyMs;
    public bool IsRunning => _isRunning;

    public IReadOnlyList<AudioDeviceInfo> ListDevices()
    {
        if (!OperatingSystem.IsLinux() || !PulseAudioNative.IsSimpleAvailable())
        {
            return [];
        }

        return PulseAudioNative.TryEnumerateSources();
    }

    public void Start(AudioConfig config, IAudioProcessor processor)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(processor);

        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("PulseAudio / PipeWire backend is only supported on Linux.");
        }

        if (!PulseAudioNative.IsSimpleAvailable())
        {
            throw new InvalidOperationException(
                "libpulse-simple.so.0 was not found. Install PulseAudio/PipeWire client libraries (e.g., libpulse0) or switch to ALSA.");
        }

        Stop();

        int sampleRate = config.SampleRate > 0 ? config.SampleRate : 48000;
        int chunkFrames = Math.Clamp(config.BufferFrames, 64, 1024);
        int requestedCaptureChannels = Math.Clamp(Math.Max(2, config.InputChannel + 1), 1, 8);
        string? captureDevice = string.IsNullOrWhiteSpace(config.DeviceId) || string.Equals(config.DeviceId, "default", StringComparison.Ordinal)
            ? null
            : config.DeviceId;

        IntPtr captureHandle = OpenCaptureStream(captureDevice, sampleRate, requestedCaptureChannels, chunkFrames, out int actualCaptureChannels);
        int selectedChannel = Math.Clamp(config.InputChannel, 0, actualCaptureChannels - 1);

        // Try to open stereo playback stream; if no output sink exists, fall back to capture-only processing.
        IntPtr playbackHandle = TryOpenPlaybackStream(sampleRate, chunkFrames);

        _sampleRate = sampleRate;
        _reportedLatencyMs = EstimateLatencyMs(captureHandle, playbackHandle, chunkFrames, sampleRate);
        Volatile.Write(ref _ringWrite, 0);
        Volatile.Write(ref _ringRead, 0);
        _stopRequested = false;
        _isRunning = true;

        if (playbackHandle != IntPtr.Zero)
        {
            _captureThread = new Thread(() => CaptureLoop(captureHandle, actualCaptureChannels, selectedChannel, chunkFrames, captureOnlyProcessor: null))
            {
                IsBackground = true,
                Name = "FretRun.PulseAudio.Capture",
                Priority = ThreadPriority.Highest
            };

            _playbackThread = new Thread(() => PlaybackLoop(playbackHandle, processor, chunkFrames))
            {
                IsBackground = true,
                Name = "FretRun.PulseAudio.Playback",
                Priority = ThreadPriority.Highest
            };

            _captureThread.Start();
            _playbackThread.Start();
        }
        else
        {
            _captureThread = new Thread(() => CaptureLoop(captureHandle, actualCaptureChannels, selectedChannel, chunkFrames, captureOnlyProcessor: processor))
            {
                IsBackground = true,
                Name = "FretRun.PulseAudio.CaptureOnly",
                Priority = ThreadPriority.Highest
            };
            _captureThread.Start();
        }
    }

    private static IntPtr OpenCaptureStream(
        string? device,
        int sampleRate,
        int desiredChannels,
        int chunkFrames,
        out int actualChannels)
    {
        int[] attempts = desiredChannels > 1 ? [desiredChannels, 1] : [1];
        int lastError = 0;

        foreach (int ch in attempts)
        {
            var spec = new PulseAudioNative.PaSampleSpec
            {
                Format = PulseAudioNative.PaSampleFloat32Le,
                Rate = (uint)sampleRate,
                Channels = (byte)ch
            };

            var attr = new PulseAudioNative.PaBufferAttr
            {
                MaxLength = uint.MaxValue,
                TLength = uint.MaxValue,
                PreBuf = uint.MaxValue,
                MinReq = uint.MaxValue,
                FragSize = (uint)(chunkFrames * ch * sizeof(float))
            };

            IntPtr handle = PulseAudioNative.SimpleNew(
                server: null,
                name: "FretRun",
                dir: PulseAudioNative.PaStreamRecord,
                dev: device,
                streamName: "Guitar Input",
                ss: ref spec,
                map: IntPtr.Zero,
                attr: ref attr,
                error: out int error);

            if (handle != IntPtr.Zero)
            {
                actualChannels = ch;
                return handle;
            }

            lastError = error;
        }

        throw new InvalidOperationException(
            $"Failed to open PulseAudio/PipeWire capture stream ({device ?? "default"}): {PulseAudioNative.GetErrorMessage(lastError)}");
    }

    private static IntPtr TryOpenPlaybackStream(int sampleRate, int chunkFrames)
    {
        var spec = new PulseAudioNative.PaSampleSpec
        {
            Format = PulseAudioNative.PaSampleFloat32Le,
            Rate = (uint)sampleRate,
            Channels = 2
        };

        uint periodBytes = (uint)(chunkFrames * 2 * sizeof(float));
        uint targetBytes = (uint)(Math.Max(chunkFrames * 2, 256) * 2 * sizeof(float));
        var attr = new PulseAudioNative.PaBufferAttr
        {
            MaxLength = uint.MaxValue,
            TLength = targetBytes,
            PreBuf = periodBytes,
            MinReq = periodBytes,
            FragSize = uint.MaxValue
        };

        return PulseAudioNative.SimpleNew(
            server: null,
            name: "FretRun",
            dir: PulseAudioNative.PaStreamPlayback,
            dev: null,
            streamName: "FretRun Audio Output",
            ss: ref spec,
            map: IntPtr.Zero,
            attr: ref attr,
            error: out _);
    }

    private static double EstimateLatencyMs(IntPtr captureHandle, IntPtr playbackHandle, int chunkFrames, int sampleRate)
    {
        double fallbackMs = (chunkFrames * 2.0 * 1000.0) / sampleRate;
        try
        {
            double totalUs = 0.0;
            if (captureHandle != IntPtr.Zero)
            {
                ulong capUs = PulseAudioNative.SimpleGetLatency(captureHandle, out int err);
                if (err == 0 && capUs != ulong.MaxValue)
                {
                    totalUs += capUs;
                }
            }

            if (playbackHandle != IntPtr.Zero)
            {
                ulong playUs = PulseAudioNative.SimpleGetLatency(playbackHandle, out int err);
                if (err == 0 && playUs != ulong.MaxValue)
                {
                    totalUs += playUs;
                }
            }

            if (totalUs > 0.0 && totalUs < 500_000.0)
            {
                return totalUs / 1000.0;
            }
        }
        catch
        {
        }

        return fallbackMs;
    }

    // RT-SAFE after buffer pre-allocation: zero heap allocations, zero locks.
    // Owns captureHandle and frees it in finally to prevent use-after-free on Stop().
    private void CaptureLoop(
        IntPtr captureHandle,
        int channels,
        int selectedChannel,
        int chunkFrames,
        IAudioProcessor? captureOnlyProcessor)
    {
        float[] interleaved = new float[chunkFrames * channels];
        float[] mono = new float[chunkFrames];
        float[] captureOnlyOut = captureOnlyProcessor is not null ? new float[chunkFrames * 2] : [];
        nuint byteCount = (nuint)(interleaved.Length * sizeof(float));
        long samplePos = 0;

        try
        {
            while (!_stopRequested)
            {
                int res = PulseAudioNative.SimpleRead(
                    captureHandle,
                    ref MemoryMarshal.GetArrayDataReference(interleaved),
                    byteCount,
                    out _);

                if (res < 0 || _stopRequested)
                {
                    break;
                }

                for (int i = 0; i < chunkFrames; i++)
                {
                    mono[i] = interleaved[i * channels + selectedChannel];
                }

                if (captureOnlyProcessor is not null)
                {
                    captureOnlyOut.AsSpan().Clear();
                    captureOnlyProcessor.Process(mono, captureOnlyOut, samplePos);
                    samplePos += chunkFrames;
                }
                else
                {
                    WriteRing(mono);
                }
            }
        }
        finally
        {
            try { PulseAudioNative.SimpleFree(captureHandle); } catch { }
        }
    }

    // RT-SAFE after buffer pre-allocation: zero heap allocations, zero locks.
    // Owns playbackHandle and frees it in finally to prevent use-after-free on Stop().
    private void PlaybackLoop(IntPtr playbackHandle, IAudioProcessor processor, int chunkFrames)
    {
        float[] inScratch = new float[chunkFrames];
        float[] outStereo = new float[chunkFrames * 2];
        nuint byteCount = (nuint)(outStereo.Length * sizeof(float));
        long samplePos = 0;

        try
        {
            while (!_stopRequested)
            {
                int read = ReadRing(inScratch);
                if (read < chunkFrames)
                {
                    inScratch.AsSpan(read).Clear();
                }

                outStereo.AsSpan().Clear();
                processor.Process(inScratch, outStereo, samplePos);
                samplePos += chunkFrames;

                int res = PulseAudioNative.SimpleWrite(
                    playbackHandle,
                    ref MemoryMarshal.GetArrayDataReference(outStereo),
                    byteCount,
                    out _);

                if (res < 0)
                {
                    break;
                }
            }
        }
        finally
        {
            try { PulseAudioNative.SimpleFlush(playbackHandle, out _); } catch { }
            try { PulseAudioNative.SimpleFree(playbackHandle); } catch { }
        }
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
        _stopRequested = true;
        _isRunning = false;

        var cap = _captureThread;
        var play = _playbackThread;
        _captureThread = null;
        _playbackThread = null;

        if (play is not null && play.IsAlive && play != Thread.CurrentThread)
        {
            play.Join(1000);
        }

        if (cap is not null && cap.IsAlive && cap != Thread.CurrentThread)
        {
            cap.Join(1000);
        }
    }

    public void Dispose() => Stop();
}
