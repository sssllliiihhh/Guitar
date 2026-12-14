// SPDX-License-Identifier: GPL-3.0-or-later

#pragma warning disable CS0618 // NAudio 3.3 marks AsioOut.AudioAvailable obsolete in favor of AsioDevice.InitDuplex

using System.Runtime.Versioning;
using FretRun.Core;
using NAudio.Wave;

namespace FretRun.Audio;

/// <summary>
/// Full-duplex Windows ASIO audio backend via NAudio.Asio.
/// Synchronized input+output in a single low-latency real-time callback with zero heap allocations.
/// Note: "ASIO" is a trademark of Steinberg Media Technologies GmbH; used strictly as a driver type label.
/// </summary>
public sealed class AsioBackend : IAudioBackend
{
    private AsioOut? _asio;
    private IAudioProcessor? _processor;
    private int _sampleRate = 48000;
    private double _reportedLatencyMs = 5.0;
    private volatile bool _isRunning;

    // Pre-allocated RT buffers
    private float[] _interleavedIn = new float[8192];
    private float[] _monoIn = new float[4096];
    private readonly float[] _outputRing = new float[32768];
    private const int OutRingMask = 32767;
    private int _outWrite;
    private int _outRead;
    private readonly float[] _outScratch = new float[8192];
    private int _inputChannelCount = 2;
    private int _selectedInputChannel;
    private long _samplePos;

    public AudioBackendType BackendType => AudioBackendType.Asio;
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
            string[] names = AsioOut.GetDriverNames();
            for (int i = 0; i < names.Length; i++)
            {
                devices.Add(new AudioDeviceInfo(
                    names[i],
                    names[i],
                    AudioBackendType.Asio,
                    2,
                    2,
                    48000,
                    i == 0));
            }
        }
        catch
        {
            // No ASIO drivers registered on this system.
        }

        return devices;
    }

    public void Start(AudioConfig config, IAudioProcessor processor)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("ASIO backend is only supported on Windows.");
        }

        Stop();

        string[] drivers = AsioOut.GetDriverNames();
        if (drivers.Length == 0)
        {
            throw new InvalidOperationException("No ASIO audio drivers found on this machine.");
        }

        string driverName = !string.IsNullOrWhiteSpace(config.DeviceId) && drivers.Contains(config.DeviceId)
            ? config.DeviceId
            : drivers[0];

        try
        {
            _asio = new AsioOut(driverName);
            _processor = processor;

            int driverInputs = _asio.DriverInputChannelCount;
            if (driverInputs <= 0)
            {
                throw new InvalidOperationException(
                    $"ASIO driver '{driverName}' reports 0 input channels. Check that the input device is enabled in the ASIO control panel.");
            }

            _sampleRate = SelectSupportedSampleRate(_asio, config.SampleRate > 0 ? config.SampleRate : 48000);
            _inputChannelCount = Math.Min(driverInputs, 8);
            _selectedInputChannel = Math.Clamp(config.InputChannel, 0, _inputChannelCount - 1);
            _samplePos = 0;
            Volatile.Write(ref _outWrite, 0);
            Volatile.Write(ref _outRead, 0);

            IWaveProvider? outProvider = _asio.DriverOutputChannelCount >= 2
                ? new AsioOutputProvider(this, _sampleRate).ToWaveProvider()
                : null;
            _asio.AudioAvailable += OnAsioAudioAvailable;
            _asio.InitRecordAndPlayback(outProvider, _inputChannelCount, _sampleRate);

            int framesPerBuffer = _asio.FramesPerBuffer;
            int maxFrames = Math.Max(4096, framesPerBuffer * 2);
            _interleavedIn = new float[maxFrames * _inputChannelCount];
            _monoIn = new float[maxFrames];
            _reportedLatencyMs = (framesPerBuffer * 1000.0) / _sampleRate;

            _isRunning = true;
            _asio.Play();
        }
        catch
        {
            Stop();
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static int SelectSupportedSampleRate(AsioOut asio, int preferred)
    {
        int[] candidates = preferred is 48000 or 44100
            ? [preferred, preferred == 48000 ? 44100 : 48000]
            : [preferred, 48000, 44100];

        foreach (int sr in candidates)
        {
            try
            {
                if (asio.IsSampleRateSupported(sr))
                {
                    return sr;
                }
            }
            catch
            {
                // Ignore and try next candidate.
            }
        }

        return preferred;
    }

    // RT-SAFE: zero heap allocations, zero locks.
    [SupportedOSPlatform("windows")]
    private void OnAsioAudioAvailable(object? sender, AsioAudioAvailableEventArgs e)
    {
        if (_processor is null || e.SamplesPerBuffer <= 0)
        {
            return;
        }

        int frames = Math.Min(e.SamplesPerBuffer, _monoIn.Length);
        int totalInterleaved = frames * _inputChannelCount;
        if (totalInterleaved > _interleavedIn.Length)
        {
            return;
        }

        e.GetAsInterleavedSamples(_interleavedIn);
        for (int i = 0; i < frames; i++)
        {
            _monoIn[i] = _interleavedIn[i * _inputChannelCount + _selectedInputChannel];
        }

        int outFloats = Math.Min(frames * 2, _outScratch.Length);
        var outSpan = _outScratch.AsSpan(0, outFloats);
        outSpan.Clear();

        _processor.Process(_monoIn.AsSpan(0, frames), outSpan, _samplePos);
        _samplePos += frames;

        WriteOutRing(outSpan);
    }

    private void WriteOutRing(ReadOnlySpan<float> src)
    {
        int w = Volatile.Read(ref _outWrite);
        int r = Volatile.Read(ref _outRead);
        int free = (r - w - 1) & OutRingMask;
        int count = Math.Min(src.Length, free);
        for (int i = 0; i < count; i++)
        {
            _outputRing[(w + i) & OutRingMask] = src[i];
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
            dst[i] = _outputRing[(r + i) & OutRingMask];
        }

        Volatile.Write(ref _outRead, (r + count) & OutRingMask);
        return count;
    }

    public bool ShowControlPanel()
    {
        if (!OperatingSystem.IsWindows() || _asio is null)
        {
            return false;
        }

        _asio.ShowControlPanel();
        return true;
    }

    public static IDisposable OpenControlPanel(string? deviceId)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("ASIO control panel is only supported on Windows.");
        }

        string[] drivers = AsioOut.GetDriverNames();
        if (drivers.Length == 0)
        {
            throw new InvalidOperationException("No ASIO audio drivers found on this machine.");
        }

        string driverName = !string.IsNullOrWhiteSpace(deviceId) && drivers.Contains(deviceId)
            ? deviceId
            : drivers[0];

        var asio = new AsioOut(driverName);
        try
        {
            asio.ShowControlPanel();
            return asio;
        }
        catch
        {
            asio.Dispose();
            throw;
        }
    }

    public void Stop()
    {
        _isRunning = false;
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        if (_asio is not null)
        {
            _asio.AudioAvailable -= OnAsioAudioAvailable;
            try { _asio.Stop(); } catch { }
            _asio.Dispose();
            _asio = null;
        }

        _processor = null;
    }

    public void Dispose() => Stop();

    private sealed class AsioOutputProvider : ISampleProvider
    {
        private readonly AsioBackend _owner;

        public AsioOutputProvider(AsioBackend owner, int sampleRate)
        {
            _owner = owner;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(Span<float> buffer)
        {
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
