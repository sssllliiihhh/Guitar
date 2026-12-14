// SPDX-License-Identifier: GPL-3.0-or-later

#pragma warning disable CS0618 // NAudio 3.3 WasapiOut compatibility for optional speaker monitoring

using FretRun.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace FretRun.Audio;

/// <summary>
/// Virtual audio backend that streams a pre-recorded WAV or SyntheticGuitar float buffer
/// through IAudioProcessor. Supports both accelerated deterministic execution (for E2E tests)
/// and real-time wall-clock pacing with optional Windows speaker playback (for GUI Demo Mode).
/// </summary>
public sealed class FileBackend : IAudioBackend
{
    private readonly float[] _inputSamples;
    private readonly int _sampleRate;
    private readonly bool _realTimePacing;
    private readonly bool _enableSpeakerOutput;
    private readonly int _chunkSize;
    private bool _outputOnly;

    // The session schedules the demo notes. Playback ends on the song clock,
    // not when a fixed-length input file runs out.
    public static FileBackend CreateDemoOutput(int sampleRate) =>
        new([], sampleRate, realTimePacing: true, enableSpeakerOutput: true) { _outputOnly = true };

    private CancellationTokenSource? _cts;
    private Thread? _thread;
    private WasapiOut? _speakerOut;
    private volatile bool _isRunning;
    private volatile bool _isPaused;
    private long _currentPos;
    private long _pendingSeekSample = -1;

    // Pre-allocated stereo output ring for Demo Mode speaker playback
    private readonly float[] _outRing = new float[65536];
    private const int OutRingMask = 65535;
    private int _outWrite;
    private int _outRead;

    public FileBackend(
        float[] inputSamples,
        int sampleRate = 48000,
        bool realTimePacing = false,
        int chunkSize = 128,
        bool enableSpeakerOutput = false)
    {
        _inputSamples = inputSamples ?? throw new ArgumentNullException(nameof(inputSamples));
        _sampleRate = sampleRate > 0 ? sampleRate : 48000;
        _realTimePacing = realTimePacing;
        _enableSpeakerOutput = enableSpeakerOutput && realTimePacing;
        _chunkSize = Math.Max(32, chunkSize);
    }

    public AudioBackendType BackendType => AudioBackendType.File;
    public int SampleRate => _sampleRate;
    public double ReportedLatencyMs => (_chunkSize * 1000.0) / _sampleRate;
    public bool IsRunning => _isRunning;
    public bool IsRealTime => _realTimePacing;

    public bool IsPaused
    {
        get => _isPaused;
        set
        {
            _isPaused = value;
            if (_speakerOut is not null && OperatingSystem.IsWindows())
            {
                try
                {
                    if (value)
                    {
                        _speakerOut.Pause();
                        Volatile.Write(ref _outRead, Volatile.Read(ref _outWrite));
                    }
                    else if (_isRunning)
                    {
                        _speakerOut.Play();
                    }
                }
                catch
                {
                }
            }
        }
    }

    public event Action? PlaybackCompleted;

    public IReadOnlyList<AudioDeviceInfo> ListDevices() =>
    [
        new AudioDeviceInfo("file-virtual", "Virtual Synthetic Guitar / File Input", AudioBackendType.File, 1, 2, _sampleRate, true)
    ];

    public void Start(AudioConfig config, IAudioProcessor processor)
    {
        Stop();

        Volatile.Write(ref _outWrite, 0);
        Volatile.Write(ref _outRead, 0);

        if (_enableSpeakerOutput && OperatingSystem.IsWindows())
        {
            TryStartSpeakerOutput();
        }

        _cts = new CancellationTokenSource();
        _isRunning = true;

        var token = _cts.Token;
        _thread = new Thread(() => PumpLoop(processor, token, realTime: _realTimePacing))
        {
            IsBackground = true,
            Name = _realTimePacing ? "FretRun.FileBackend.RT" : "FretRun.FileBackend",
            Priority = _realTimePacing ? ThreadPriority.AboveNormal : ThreadPriority.Normal
        };
        _thread.Start();
    }

    public void SeekSeconds(double seconds)
    {
        if (!_outputOnly)
        {
            long target = Math.Clamp((long)Math.Round(seconds * _sampleRate), 0, Math.Max(0, _inputSamples.Length - 1));
            Interlocked.Exchange(ref _pendingSeekSample, target);
        }
        Volatile.Write(ref _outRead, Volatile.Read(ref _outWrite));
    }

    /// <summary>
    /// Synchronously pumps the entire input buffer through the processor as fast as possible.
    /// Ideal for deterministic E2E tests.
    /// </summary>
    public void RunSynchronously(IAudioProcessor processor, CancellationToken cancellationToken = default)
    {
        _isRunning = true;
        try
        {
            PumpLoop(processor, cancellationToken, realTime: false);
        }
        finally
        {
            _isRunning = false;
        }
    }

    private void TryStartSpeakerOutput()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var renderDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var provider = new SpeakerSampleProvider(this, _sampleRate);
            _speakerOut = new WasapiOut(renderDevice, AudioClientShareMode.Shared, useEventSync: true, latency: 25);
            _speakerOut.Init(provider);
            _speakerOut.Play();
        }
        catch
        {
            if (OperatingSystem.IsWindows())
            {
                _speakerOut?.Dispose();
            }

            _speakerOut = null;
        }
    }

    private void PumpLoop(IAudioProcessor processor, CancellationToken token, bool realTime)
    {
        float[] inChunk = new float[_chunkSize];
        float[] outChunk = new float[_chunkSize * 2]; // stereo interleaved output
        long pos = 0;
        long initialSeek = Interlocked.Exchange(ref _pendingSeekSample, -1);
        if (initialSeek > 0)
        {
            pos = Math.Clamp(initialSeek, 0, Math.Max(0, _inputSamples.Length - 1));
        }

        Interlocked.Exchange(ref _currentPos, pos);

        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            long pausedAccumMs = 0;
            double syncAnchorAudioSec = pos / (double)_sampleRate;
            double syncAnchorWallMs = 0.0;

            while (!token.IsCancellationRequested && (_outputOnly || pos < _inputSamples.Length))
            {
                long seekTo = Interlocked.Exchange(ref _pendingSeekSample, -1);
                if (seekTo >= 0)
                {
                    pos = Math.Clamp(seekTo, 0, Math.Max(0, _inputSamples.Length - 1));
                    syncAnchorAudioSec = pos / (double)_sampleRate;
                    syncAnchorWallMs = sw.ElapsedMilliseconds - pausedAccumMs;
                }

                if (_isPaused)
                {
                    long pauseStart = sw.ElapsedMilliseconds;
                    Thread.Sleep(10);
                    pausedAccumMs += sw.ElapsedMilliseconds - pauseStart;
                    continue;
                }

                if (!_outputOnly)
                {
                    int avail = (int)Math.Min(_chunkSize, _inputSamples.Length - pos);
                    _inputSamples.AsSpan((int)pos, avail).CopyTo(inChunk);
                    inChunk.AsSpan(avail).Clear();
                }

                outChunk.AsSpan().Clear();
                processor.Process(inChunk, outChunk, pos);
                pos += _chunkSize;
                Interlocked.Exchange(ref _currentPos, pos);

                if (_speakerOut is not null && !_isPaused)
                {
                    WriteOutRing(outChunk);
                }

                if (realTime)
                {
                    double targetDeltaSec = (pos / (double)_sampleRate) - syncAnchorAudioSec;
                    double elapsedDeltaSec = ((sw.ElapsedMilliseconds - pausedAccumMs) - syncAnchorWallMs) / 1000.0;
                    double remainingMs = (targetDeltaSec - elapsedDeltaSec) * 1000.0;
                    if (remainingMs > 2.0)
                    {
                        Thread.Sleep((int)(remainingMs - 1.0));
                    }
                }
            }
        }
        finally
        {
            _isRunning = false;
            PlaybackCompleted?.Invoke();
        }
    }

    private void WriteOutRing(ReadOnlySpan<float> src)
    {
        int w = Volatile.Read(ref _outWrite);
        int r = Volatile.Read(ref _outRead);
        int free = (r - w - 1) & OutRingMask;
        int count = Math.Min(src.Length, free);
        for (int i = 0; i < count; i++)
        {
            _outRing[(w + i) & OutRingMask] = src[i];
        }

        Volatile.Write(ref _outWrite, (w + count) & OutRingMask);
    }

    private int ReadOutRing(Span<float> dst)
    {
        int w = Volatile.Read(ref _outWrite);
        int r = Volatile.Read(ref _outRead);
        int avail = (w - r) & OutRingMask;
        int count = Math.Min(dst.Length, avail);
        for (int i = 0; i < count; i++)
        {
            dst[i] = _outRing[(r + i) & OutRingMask];
        }

        Volatile.Write(ref _outRead, (r + count) & OutRingMask);
        return count;
    }

    public void Stop()
    {
        _cts?.Cancel();
        if (_thread is not null && _thread.IsAlive && _thread != Thread.CurrentThread)
        {
            _thread.Join(1000);
        }

        _cts?.Dispose();
        _cts = null;
        _thread = null;

        if (_speakerOut is not null && OperatingSystem.IsWindows())
        {
            try { _speakerOut.Stop(); } catch { }
            _speakerOut.Dispose();
            _speakerOut = null;
        }

        _isRunning = false;
    }

    public void Dispose() => Stop();

    private sealed class SpeakerSampleProvider : ISampleProvider
    {
        private readonly FileBackend _owner;

        public SpeakerSampleProvider(FileBackend owner, int sampleRate)
        {
            _owner = owner;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(Span<float> buffer)
        {
            if (_owner._isPaused)
            {
                buffer.Clear();
                return buffer.Length;
            }

            int read = _owner.ReadOutRing(buffer);
            if (read < buffer.Length)
            {
                buffer.Slice(read).Clear();
            }

            return buffer.Length;
        }

        public int Read(float[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    }
}
