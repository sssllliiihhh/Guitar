// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;

namespace FretRun.Core;

public enum AudioBackendType
{
    WasapiShared,
    WasapiExclusive,
    Asio,
    File,
    PulseAudio,
    Alsa
}

public static class AudioBackendDefaults
{
    public static AudioBackendType DefaultLiveBackend =>
        OperatingSystem.IsLinux() ? AudioBackendType.PulseAudio : AudioBackendType.WasapiShared;

    public static IReadOnlyList<AudioBackendType> SupportedLiveBackends =>
        OperatingSystem.IsLinux()
            ? [AudioBackendType.PulseAudio, AudioBackendType.Alsa]
            : [AudioBackendType.WasapiShared, AudioBackendType.WasapiExclusive, AudioBackendType.Asio];
}

public sealed record AudioDeviceInfo(
    string Id,
    string Name,
    AudioBackendType Backend,
    int MaxInputChannels,
    int MaxOutputChannels,
    int DefaultSampleRate,
    bool IsDefault);

public sealed record AudioConfig(
    AudioBackendType Backend = AudioBackendType.WasapiShared,
    string? DeviceId = null,
    int InputChannel = 0,
    int SampleRate = 48000,
    int BufferFrames = 128,
    double InputLatencyOffsetMs = 0.0,
    double VideoLatencyOffsetMs = 0.0);

/// <summary>
/// Real-time audio callback interface. Implementations MUST be RT-safe:
/// no heap allocations, no locks, no LINQ, no async, no logging.
/// </summary>
public interface IAudioProcessor
{
    void Process(ReadOnlySpan<float> input, Span<float> output, long samplePos);
}

/// <summary>
/// Hardware or virtual audio I/O backend.
/// </summary>
public interface IAudioBackend : IDisposable
{
    AudioBackendType BackendType { get; }
    IReadOnlyList<AudioDeviceInfo> ListDevices();
    void Start(AudioConfig config, IAudioProcessor processor);
    void Stop();
    int SampleRate { get; }
    double ReportedLatencyMs { get; }
    bool IsRunning { get; }
}

/// <summary>
/// Single source of truth for song playback time driven by the audio output sample counter.
/// Lock-free and safe to read from DSP, Judge, and UI render threads.
/// </summary>
public sealed class SongClock
{
    private long _samplePosition;
    private long _lastAdvanceTimestamp;
    private double _songSeconds;
    private double _speed = 1.0;
    private int _sampleRate = 48000;
    private volatile bool _isPaused;
    private volatile bool _isWaiting;

    public SongClock(int sampleRate = 48000)
    {
        _sampleRate = sampleRate > 0 ? sampleRate : 48000;
        _lastAdvanceTimestamp = Stopwatch.GetTimestamp();
    }

    public int SampleRate
    {
        get => Volatile.Read(ref _sampleRate);
        set => Volatile.Write(ref _sampleRate, value > 0 ? value : 48000);
    }

    public long SamplePosition => Interlocked.Read(ref _samplePosition);

    public double Seconds => Volatile.Read(ref _songSeconds);

    public double Speed
    {
        get => Volatile.Read(ref _speed);
        set => Volatile.Write(ref _speed, Math.Clamp(value, 0.25, 1.5));
    }

    public bool IsPaused
    {
        get => _isPaused;
        set => _isPaused = value;
    }

    public bool IsWaiting
    {
        get => _isWaiting;
        set => _isWaiting = value;
    }

    /// <summary>
    /// Called strictly from the audio thread once per audio callback buffer.
    /// </summary>
    public void AdvanceSamples(int frames) => AdvanceSamples(frames, _isWaiting);

    public void AdvanceSamples(int frames, bool waitingAtBlockStart)
    {
        if (frames <= 0)
        {
            return;
        }

        Interlocked.Add(ref _samplePosition, frames);
        Volatile.Write(ref _lastAdvanceTimestamp, Stopwatch.GetTimestamp());

        if (_isPaused || waitingAtBlockStart)
        {
            return;
        }

        double sr = Volatile.Read(ref _sampleRate);
        double spd = Volatile.Read(ref _speed);
        double nextSec = Volatile.Read(ref _songSeconds) + (frames / sr) * spd;
        Volatile.Write(ref _songSeconds, nextSec);
    }

    public void SeekToSeconds(double seconds)
    {
        Volatile.Write(ref _songSeconds, Math.Max(0.0, seconds));
        Volatile.Write(ref _lastAdvanceTimestamp, Stopwatch.GetTimestamp());
    }

    public void Reset(double startSeconds = 0.0)
    {
        Interlocked.Exchange(ref _samplePosition, 0);
        Volatile.Write(ref _songSeconds, startSeconds);
        Volatile.Write(ref _lastAdvanceTimestamp, Stopwatch.GetTimestamp());
        _isPaused = false;
        _isWaiting = false;
    }

    /// <summary>
    /// Smoothly interpolates song time for 60–144 FPS UI rendering between audio callbacks.
    /// </summary>
    public double GetInterpolatedSeconds()
    {
        double baseSec = Volatile.Read(ref _songSeconds);
        if (_isPaused || _isWaiting)
        {
            return baseSec;
        }

        long lastTicks = Volatile.Read(ref _lastAdvanceTimestamp);
        double elapsed = Stopwatch.GetElapsedTime(lastTicks).TotalSeconds;
        // Clamp extrapolation so a stalled audio callback never runs away visually.
        double clamped = Math.Clamp(elapsed, 0.0, 0.05);
        return baseSec + clamped * Volatile.Read(ref _speed);
    }
}
