// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FretRun.Audio.Linux;
using FretRun.Core;

namespace FretRun.Audio;

/// <summary>
/// Direct Linux ALSA (libasound.so.2) full-duplex audio backend.
/// Supports default/pipewire/pulse PCMs as well as direct USB audio interfaces (plughw:/hw:)
/// with automatic format negotiation (FLOAT_LE, S32_LE, S24_3LE, S24_LE, S16_LE) and xrun recovery.
/// </summary>
public sealed class AlsaBackend : IAudioBackend
{
    private const int RingSize = 65536;
    private const int RingMask = RingSize - 1;

    private readonly float[] _captureRing = new float[RingSize];
    private int _ringWrite;
    private int _ringRead;

    private volatile bool _isRunning;
    private volatile bool _stopRequested;
    private int _sampleRate = 48000;
    private double _reportedLatencyMs = 8.0;

    private Thread? _captureThread;
    private Thread? _playbackThread;

    public AudioBackendType BackendType => AudioBackendType.Alsa;
    public int SampleRate => _sampleRate;
    public double ReportedLatencyMs => _reportedLatencyMs;
    public bool IsRunning => _isRunning;

    public IReadOnlyList<AudioDeviceInfo> ListDevices()
    {
        if (!OperatingSystem.IsLinux() || !AlsaNative.IsAvailable())
        {
            return [];
        }

        return AlsaNative.TryEnumerateCaptureDevices();
    }

    public void Start(AudioConfig config, IAudioProcessor processor)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(processor);

        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("ALSA backend is only supported on Linux.");
        }

        if (!AlsaNative.IsAvailable())
        {
            throw new InvalidOperationException("libasound.so.2 (ALSA) was not found on this Linux system.");
        }

        Stop();

        string captureDevice = string.IsNullOrWhiteSpace(config.DeviceId) ? "default" : config.DeviceId;
        int requestedSr = config.SampleRate > 0 ? config.SampleRate : 48000;
        int requestedPeriod = Math.Clamp(config.BufferFrames, 64, 1024);
        int desiredCaptureChannels = Math.Clamp(Math.Max(2, config.InputChannel + 1), 1, 16);

        int openErr = AlsaNative.PcmOpen(out IntPtr captureHandle, captureDevice, AlsaNative.StreamCapture, 0);
        if (openErr < 0 || captureHandle == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                $"Failed to open ALSA capture device '{captureDevice}': {AlsaNative.GetErrorMessage(openErr)}");
        }

        AlsaPcmConfig captureCfg;
        try
        {
            captureCfg = AlsaNative.ConfigurePcm(captureHandle, requestedSr, desiredCaptureChannels, requestedPeriod, periodCount: 3);
        }
        catch
        {
            AlsaNative.PcmClose(captureHandle);
            throw;
        }

        IntPtr playbackHandle = TryOpenPlayback(captureDevice, captureCfg.SampleRate, requestedPeriod, out AlsaPcmConfig playbackCfg);

        _sampleRate = captureCfg.SampleRate;
        int selectedChannel = Math.Clamp(config.InputChannel, 0, captureCfg.Channels - 1);
        _reportedLatencyMs = (captureCfg.PeriodFrames * 2.0 * 1000.0) / Math.Max(8000, _sampleRate);
        Volatile.Write(ref _ringWrite, 0);
        Volatile.Write(ref _ringRead, 0);
        _stopRequested = false;
        _isRunning = true;

        if (playbackHandle != IntPtr.Zero)
        {
            _captureThread = new Thread(() => CaptureLoop(captureHandle, captureCfg, selectedChannel, captureOnlyProcessor: null))
            {
                IsBackground = true,
                Name = "FretRun.ALSA.Capture",
                Priority = ThreadPriority.Highest
            };

            _playbackThread = new Thread(() => PlaybackLoop(playbackHandle, playbackCfg, processor))
            {
                IsBackground = true,
                Name = "FretRun.ALSA.Playback",
                Priority = ThreadPriority.Highest
            };

            _captureThread.Start();
            _playbackThread.Start();
        }
        else
        {
            _captureThread = new Thread(() => CaptureLoop(captureHandle, captureCfg, selectedChannel, captureOnlyProcessor: processor))
            {
                IsBackground = true,
                Name = "FretRun.ALSA.CaptureOnly",
                Priority = ThreadPriority.Highest
            };
            _captureThread.Start();
        }
    }

    private static IntPtr TryOpenPlayback(string captureDevice, int sampleRate, int periodFrames, out AlsaPcmConfig playbackCfg)
    {
        // Try the same device first (ideal for full-duplex USB audio interfaces like Focusrite/Behringer),
        // then fall back to the system default ALSA output.
        string[] candidates = string.Equals(captureDevice, "default", StringComparison.Ordinal)
            ? ["default"]
            : [captureDevice, "default"];

        foreach (string dev in candidates)
        {
            if (AlsaNative.PcmOpen(out IntPtr handle, dev, AlsaNative.StreamPlayback, 0) == 0 && handle != IntPtr.Zero)
            {
                try
                {
                    playbackCfg = AlsaNative.ConfigurePcm(handle, sampleRate, desiredChannels: 2, periodFrames, periodCount: 3);
                    return handle;
                }
                catch
                {
                    try { AlsaNative.PcmClose(handle); } catch { }
                }
            }
        }

        playbackCfg = default;
        return IntPtr.Zero;
    }

    // RT-SAFE after buffer pre-allocation: zero heap allocations, zero locks.
    // Owns captureHandle and closes it in finally to prevent use-after-free on Stop().
    private void CaptureLoop(
        IntPtr captureHandle,
        AlsaPcmConfig cfg,
        int selectedChannel,
        IAudioProcessor? captureOnlyProcessor)
    {
        int periodFrames = Math.Max(32, cfg.PeriodFrames);
        int bps = AlsaPcmFormatHelper.GetBytesPerSample(cfg.Format);
        byte[] rawBuf = new byte[periodFrames * cfg.Channels * bps];
        float[] monoBuf = new float[periodFrames];
        float[] captureOnlyOut = captureOnlyProcessor is not null ? new float[periodFrames * 2] : [];
        long samplePos = 0;

        try
        {
            // Explicitly start capture stream so snd_pcm_wait returns as soon as frames arrive.
            AlsaNative.PcmStart(captureHandle);

            while (!_stopRequested)
            {
                int waitRes = AlsaNative.PcmWait(captureHandle, 100);
                if (_stopRequested)
                {
                    break;
                }

                if (waitRes == 0)
                {
                    continue;
                }

                if (waitRes < 0)
                {
                    if (AlsaNative.PcmRecover(captureHandle, waitRes, silent: 1) < 0)
                    {
                        break;
                    }

                    AlsaNative.PcmStart(captureHandle);
                    continue;
                }

                nint framesRead = AlsaNative.PcmReadI(
                    captureHandle,
                    ref MemoryMarshal.GetArrayDataReference(rawBuf),
                    (nuint)periodFrames);

                if (framesRead < 0)
                {
                    int err = (int)framesRead;
                    if (err == AlsaNative.ErrAgain)
                    {
                        continue;
                    }

                    if (AlsaNative.PcmRecover(captureHandle, err, silent: 1) < 0)
                    {
                        break;
                    }

                    AlsaNative.PcmStart(captureHandle);
                    continue;
                }

                int decoded = AlsaPcmFormatHelper.DecodeSelectedChannel(
                    rawBuf,
                    (int)framesRead,
                    cfg.Channels,
                    selectedChannel,
                    cfg.Format,
                    monoBuf);

                if (decoded <= 0)
                {
                    continue;
                }

                if (captureOnlyProcessor is not null)
                {
                    var outSpan = captureOnlyOut.AsSpan(0, decoded * 2);
                    outSpan.Clear();
                    captureOnlyProcessor.Process(monoBuf.AsSpan(0, decoded), outSpan, samplePos);
                    samplePos += decoded;
                }
                else
                {
                    WriteRing(monoBuf.AsSpan(0, decoded));
                }
            }
        }
        finally
        {
            try { AlsaNative.PcmDrop(captureHandle); } catch { }
            try { AlsaNative.PcmClose(captureHandle); } catch { }
        }
    }

    // RT-SAFE after buffer pre-allocation: zero heap allocations, zero locks.
    // Owns playbackHandle and closes it in finally to prevent use-after-free on Stop().
    private void PlaybackLoop(IntPtr playbackHandle, AlsaPcmConfig cfg, IAudioProcessor processor)
    {
        int periodFrames = Math.Max(32, cfg.PeriodFrames);
        int bps = AlsaPcmFormatHelper.GetBytesPerSample(cfg.Format);
        int frameBytes = cfg.Channels * bps;
        float[] inScratch = new float[periodFrames];
        float[] stereoOut = new float[periodFrames * 2];
        byte[] rawOut = new byte[periodFrames * frameBytes];
        long samplePos = 0;

        try
        {
            while (!_stopRequested)
            {
                int read = ReadRing(inScratch);
                if (read < periodFrames)
                {
                    inScratch.AsSpan(read).Clear();
                }

                stereoOut.AsSpan().Clear();
                processor.Process(inScratch, stereoOut, samplePos);
                samplePos += periodFrames;

                int encoded = AlsaPcmFormatHelper.EncodeStereoInterleaved(
                    stereoOut,
                    periodFrames,
                    cfg.Channels,
                    cfg.Format,
                    rawOut);

                int offsetFrames = 0;
                while (offsetFrames < encoded && !_stopRequested)
                {
                    nint written = AlsaNative.PcmWriteI(
                        playbackHandle,
                        ref rawOut[offsetFrames * frameBytes],
                        (nuint)(encoded - offsetFrames));

                    if (written < 0)
                    {
                        int err = (int)written;
                        if (err == AlsaNative.ErrAgain)
                        {
                            AlsaNative.PcmWait(playbackHandle, 20);
                            continue;
                        }

                        if (AlsaNative.PcmRecover(playbackHandle, err, silent: 1) < 0)
                        {
                            return;
                        }

                        continue;
                    }

                    if (written == 0)
                    {
                        AlsaNative.PcmWait(playbackHandle, 20);
                        continue;
                    }

                    offsetFrames += (int)written;
                }
            }
        }
        finally
        {
            try { AlsaNative.PcmDrop(playbackHandle); } catch { }
            try { AlsaNative.PcmClose(playbackHandle); } catch { }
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
