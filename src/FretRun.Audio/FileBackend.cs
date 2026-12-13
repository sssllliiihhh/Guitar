// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;

namespace FretRun.Audio;

/// <summary>
/// Virtual audio backend that streams a pre-recorded WAV or SyntheticGuitar float buffer
/// through IAudioProcessor. Supports both accelerated deterministic execution (for E2E tests)
/// and real-time wall-clock pacing (for GUI Demo mode).
/// </summary>
public sealed class FileBackend : IAudioBackend
{
    private readonly float[] _inputSamples;
    private readonly int _sampleRate;
    private readonly bool _realTimePacing;
    private readonly int _chunkSize;

    private CancellationTokenSource? _cts;
    private Thread? _thread;
    private volatile bool _isRunning;

    public FileBackend(float[] inputSamples, int sampleRate = 48000, bool realTimePacing = false, int chunkSize = 128)
    {
        _inputSamples = inputSamples ?? throw new ArgumentNullException(nameof(inputSamples));
        _sampleRate = sampleRate > 0 ? sampleRate : 48000;
        _realTimePacing = realTimePacing;
        _chunkSize = Math.Max(32, chunkSize);
    }

    public AudioBackendType BackendType => AudioBackendType.File;
    public int SampleRate => _sampleRate;
    public double ReportedLatencyMs => (_chunkSize * 1000.0) / _sampleRate;
    public bool IsRunning => _isRunning;

    public event Action? PlaybackCompleted;

    public IReadOnlyList<AudioDeviceInfo> ListDevices() =>
    [
        new AudioDeviceInfo("file-virtual", "Virtual Synthetic Guitar / File Input", AudioBackendType.File, 1, 2, _sampleRate, true)
    ];

    public void Start(AudioConfig config, IAudioProcessor processor)
    {
        Stop();

        _cts = new CancellationTokenSource();
        _isRunning = true;

        if (!_realTimePacing)
        {
            // Run asynchronously on a background worker unless caller invokes RunSynchronously.
            var token = _cts.Token;
            _thread = new Thread(() => PumpLoop(processor, token, realTime: false))
            {
                IsBackground = true,
                Name = "FretRun.FileBackend"
            };
            _thread.Start();
            return;
        }

        var rtToken = _cts.Token;
        _thread = new Thread(() => PumpLoop(processor, rtToken, realTime: true))
        {
            IsBackground = true,
            Name = "FretRun.FileBackend.RT",
            Priority = ThreadPriority.AboveNormal
        };
        _thread.Start();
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

    private void PumpLoop(IAudioProcessor processor, CancellationToken token, bool realTime)
    {
        float[] inChunk = new float[_chunkSize];
        float[] outChunk = new float[_chunkSize * 2]; // stereo interleaved output
        long pos = 0;

        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            while (!token.IsCancellationRequested && pos < _inputSamples.Length)
            {
                int avail = (int)Math.Min(_chunkSize, _inputSamples.Length - pos);
                _inputSamples.AsSpan((int)pos, avail).CopyTo(inChunk);
                if (avail < _chunkSize)
                {
                    inChunk.AsSpan(avail).Clear();
                }

                outChunk.AsSpan().Clear();
                processor.Process(inChunk, outChunk, pos);
                pos += _chunkSize;

                if (realTime)
                {
                    double targetSec = pos / (double)_sampleRate;
                    double remainingMs = (targetSec - sw.Elapsed.TotalSeconds) * 1000.0;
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
        _isRunning = false;
    }

    public void Dispose() => Stop();
}
