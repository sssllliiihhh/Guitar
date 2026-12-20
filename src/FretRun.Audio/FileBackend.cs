// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;

namespace FretRun.Audio;

/// <summary>
/// Virtual audio backend that streams a pre-recorded WAV or SyntheticGuitar float buffer
/// through IAudioProcessor. Supports both accelerated deterministic execution (for E2E tests)
/// and real-time wall-clock pacing with optional cross-platform speaker playback (for GUI Demo Mode).
/// </summary>
public sealed class FileBackend : IAudioBackend
{
    private readonly float[] _inputSamples;
    private readonly int _sampleRate;
    private readonly bool _realTimePacing;
    private readonly bool _enableSpeakerOutput;
    private readonly int _chunkSize;
    private bool _outputOnly;
    private Func<int, StereoRenderCallback, IStereoAudioOutput?> _speakerFactory = StereoAudioOutputFactory.TryCreateAndStart;

    // The session schedules the demo notes. Playback ends on the song clock,
    // not when a fixed-length input file runs out.
    public static FileBackend CreateDemoOutput(int sampleRate) =>
        CreateDemoOutput(sampleRate, StereoAudioOutputFactory.TryCreateAndStart);

    internal static FileBackend CreateDemoOutput(int sampleRate, Func<int, StereoRenderCallback, IStereoAudioOutput?> speakerFactory) =>
        new([], sampleRate, realTimePacing: true, enableSpeakerOutput: true)
        {
            _outputOnly = true,
            _speakerFactory = speakerFactory
        };

    private CancellationTokenSource? _cts;
    private Thread? _thread;
    private IStereoAudioOutput? _speakerOut;
    private volatile bool _isRunning;
    private volatile bool _isPaused;
    private long _currentPos;
    private long _pendingSeekSample = -1;

    // Buffered stereo output for realtime playback of prerecorded input.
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
            if (_speakerOut is not null)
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
        Volatile.Write(ref _currentPos, 0);
        _isPaused = false;
        _isRunning = true;

        if (_enableSpeakerOutput)
        {
            if (_outputOnly)
            {
                var silentInput = new float[_chunkSize];
                _speakerOut = _speakerFactory(_sampleRate, output => RenderDemoOutput(processor, silentInput, output));
                if (_speakerOut is not null) return;
            }
            else
            {
                _speakerOut = _speakerFactory(_sampleRate, ReadSpeakerOutput);
            }
        }

        _cts = new CancellationTokenSource();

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

    private int RenderDemoOutput(IAudioProcessor processor, float[] silentInput, Span<float> buffer)
    {
        int samples = buffer.Length;
        long position = Volatile.Read(ref _currentPos);
        while (_isRunning && !_isPaused && buffer.Length >= 2)
        {
            int frames = Math.Min(silentInput.Length, buffer.Length / 2);
            processor.Process(silentInput.AsSpan(0, frames), buffer[..(frames * 2)], position);
            position += frames;
            buffer = buffer[(frames * 2)..];
        }

        buffer.Clear();
        Volatile.Write(ref _currentPos, position);
        return samples;
    }

    private int ReadSpeakerOutput(Span<float> buffer)
    {
        if (_isPaused)
        {
            buffer.Clear();
            return buffer.Length;
        }

        int read = ReadOutRing(buffer);
        if (read < buffer.Length)
        {
            buffer.Slice(read).Clear();
        }

        return buffer.Length;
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
        bool wasDirect = _outputOnly && _speakerOut is not null;
        _isRunning = false;
        _cts?.Cancel();
        if (_thread is not null && _thread.IsAlive && _thread != Thread.CurrentThread)
        {
            _thread.Join(1000);
        }

        _cts?.Dispose();
        _cts = null;
        _thread = null;

        if (_speakerOut is not null)
        {
            try { _speakerOut.Stop(); } catch { }
            _speakerOut.Dispose();
            _speakerOut = null;
        }

        if (wasDirect) PlaybackCompleted?.Invoke();
    }

    public void Dispose() => Stop();
}
