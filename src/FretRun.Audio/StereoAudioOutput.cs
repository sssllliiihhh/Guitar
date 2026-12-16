// SPDX-License-Identifier: GPL-3.0-or-later

#pragma warning disable CS0618 // NAudio 3.3 WasapiOut compatibility for Windows speaker monitoring

using System.Runtime.InteropServices;
using FretRun.Audio.Linux;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace FretRun.Audio;

/// <summary>
/// Callback invoked on the audio playback thread to fill interleaved stereo float32 samples.
/// Must be RT-safe (no heap allocations).
/// </summary>
public delegate int StereoRenderCallback(Span<float> stereoInterleaved);

/// <summary>
/// Cross-platform stereo speaker output stream used by SongPreviewPlayer and FileBackend Demo Mode.
/// </summary>
public interface IStereoAudioOutput : IDisposable
{
    int SampleRate { get; }
    bool IsPlaying { get; }
    void Play();
    void Pause();
    void Stop();
}

/// <summary>
/// Creates the best available platform stereo speaker output (WASAPI on Windows;
/// PulseAudio/PipeWire with automatic ALSA fallback on Linux).
/// Returns null on headless environments without an audio output device.
/// </summary>
public static class StereoAudioOutputFactory
{
    public static IStereoAudioOutput? TryCreateAndStart(int sampleRate, StereoRenderCallback renderCallback)
    {
        ArgumentNullException.ThrowIfNull(renderCallback);
        int sr = sampleRate > 0 ? sampleRate : 48000;

        if (OperatingSystem.IsWindows())
        {
            return WasapiStereoOutput.TryStart(sr, renderCallback);
        }

        if (OperatingSystem.IsLinux())
        {
            return (IStereoAudioOutput?)PulseAudioStereoOutput.TryStart(sr, renderCallback)
                ?? AlsaStereoOutput.TryStart(sr, renderCallback);
        }

        return null;
    }

    private sealed class WasapiStereoOutput : IStereoAudioOutput
    {
        private WasapiOut? _wasapiOut;
        private volatile bool _isPlaying;

        private WasapiStereoOutput(WasapiOut wasapiOut, int sampleRate)
        {
            _wasapiOut = wasapiOut;
            SampleRate = sampleRate;
            _isPlaying = true;
        }

        public int SampleRate { get; }
        public bool IsPlaying => _isPlaying;

        public static WasapiStereoOutput? TryStart(int sampleRate, StereoRenderCallback renderCallback)
        {
            if (!OperatingSystem.IsWindows())
            {
                return null;
            }

            WasapiOut? wasapi = null;
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var renderDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                var provider = new CallbackSampleProvider(sampleRate, renderCallback);
                wasapi = new WasapiOut(renderDevice, AudioClientShareMode.Shared, useEventSync: true, latency: 25);
                wasapi.Init(provider);
                wasapi.Play();
                return new WasapiStereoOutput(wasapi, sampleRate);
            }
            catch
            {
                if (OperatingSystem.IsWindows())
                {
                    wasapi?.Dispose();
                }

                return null;
            }
        }

        public void Play()
        {
            if (_wasapiOut is not null && OperatingSystem.IsWindows())
            {
                try
                {
                    _wasapiOut.Play();
                    _isPlaying = true;
                }
                catch
                {
                }
            }
        }

        public void Pause()
        {
            if (_wasapiOut is not null && OperatingSystem.IsWindows())
            {
                try
                {
                    _wasapiOut.Pause();
                    _isPlaying = false;
                }
                catch
                {
                }
            }
        }

        public void Stop()
        {
            _isPlaying = false;
            if (_wasapiOut is not null && OperatingSystem.IsWindows())
            {
                try { _wasapiOut.Stop(); } catch { }
                _wasapiOut.Dispose();
                _wasapiOut = null;
            }
        }

        public void Dispose() => Stop();

        private sealed class CallbackSampleProvider(int sampleRate, StereoRenderCallback renderCallback) : ISampleProvider
        {
            public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);

            public int Read(Span<float> buffer) => renderCallback(buffer);

            public int Read(float[] buffer, int offset, int count) => renderCallback(buffer.AsSpan(offset, count));
        }
    }

    private sealed class PulseAudioStereoOutput : IStereoAudioOutput
    {
        private const int ChunkFrames = 512;

        private readonly StereoRenderCallback _renderCallback;
        private Thread? _thread;
        private volatile bool _stopRequested;
        private volatile bool _isPaused;
        private volatile bool _flushRequested;
        private volatile bool _isPlaying;

        private PulseAudioStereoOutput(IntPtr handle, int sampleRate, StereoRenderCallback renderCallback)
        {
            SampleRate = sampleRate;
            _renderCallback = renderCallback;
            _isPlaying = true;
            _thread = new Thread(() => PumpLoop(handle))
            {
                IsBackground = true,
                Name = "FretRun.PulseAudio.SpeakerOut",
                Priority = ThreadPriority.AboveNormal
            };
            _thread.Start();
        }

        public int SampleRate { get; }
        public bool IsPlaying => _isPlaying && !_isPaused;

        public static PulseAudioStereoOutput? TryStart(int sampleRate, StereoRenderCallback renderCallback)
        {
            if (!OperatingSystem.IsLinux() || !PulseAudioNative.IsSimpleAvailable())
            {
                return null;
            }

            try
            {
                var spec = new PulseAudioNative.PaSampleSpec
                {
                    Format = PulseAudioNative.PaSampleFloat32Le,
                    Rate = (uint)sampleRate,
                    Channels = 2
                };

                uint chunkBytes = ChunkFrames * 2 * sizeof(float);
                var attr = new PulseAudioNative.PaBufferAttr
                {
                    MaxLength = uint.MaxValue,
                    TLength = chunkBytes * 2,
                    PreBuf = chunkBytes,
                    MinReq = chunkBytes,
                    FragSize = uint.MaxValue
                };

                IntPtr handle = PulseAudioNative.SimpleNew(
                    server: null,
                    name: "FretRun",
                    dir: PulseAudioNative.PaStreamPlayback,
                    dev: null,
                    streamName: "FretRun Playback",
                    ss: ref spec,
                    map: IntPtr.Zero,
                    attr: ref attr,
                    error: out _);

                if (handle == IntPtr.Zero)
                {
                    return null;
                }

                return new PulseAudioStereoOutput(handle, sampleRate, renderCallback);
            }
            catch
            {
                return null;
            }
        }

        private void PumpLoop(IntPtr handle)
        {
            float[] stereo = new float[ChunkFrames * 2];
            nuint byteCount = (nuint)(stereo.Length * sizeof(float));

            try
            {
                while (!_stopRequested)
                {
                    if (_flushRequested)
                    {
                        _flushRequested = false;
                        PulseAudioNative.SimpleFlush(handle, out _);
                    }

                    if (_isPaused)
                    {
                        Thread.Sleep(10);
                        continue;
                    }

                    stereo.AsSpan().Clear();
                    int writtenFloats = _renderCallback(stereo);
                    if (writtenFloats <= 0)
                    {
                        stereo.AsSpan().Clear();
                    }

                    int res = PulseAudioNative.SimpleWrite(
                        handle,
                        ref MemoryMarshal.GetArrayDataReference(stereo),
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
                _isPlaying = false;
                try { PulseAudioNative.SimpleFlush(handle, out _); } catch { }
                try { PulseAudioNative.SimpleFree(handle); } catch { }
            }
        }

        public void Play()
        {
            _isPaused = false;
        }

        public void Pause()
        {
            _isPaused = true;
            _flushRequested = true;
        }

        public void Stop()
        {
            _stopRequested = true;
            _isPaused = false;
            _isPlaying = false;

            var t = _thread;
            _thread = null;
            if (t is not null && t.IsAlive && t != Thread.CurrentThread)
            {
                t.Join(1000);
            }
        }

        public void Dispose() => Stop();
    }

    private sealed class AlsaStereoOutput : IStereoAudioOutput
    {
        private readonly StereoRenderCallback _renderCallback;
        private Thread? _thread;
        private volatile bool _stopRequested;
        private volatile bool _isPaused;
        private volatile bool _dropRequested;
        private volatile bool _needsPrepare;
        private volatile bool _isPlaying;

        private AlsaStereoOutput(IntPtr handle, AlsaPcmConfig cfg, StereoRenderCallback renderCallback)
        {
            SampleRate = cfg.SampleRate;
            _renderCallback = renderCallback;
            _isPlaying = true;
            _thread = new Thread(() => PumpLoop(handle, cfg))
            {
                IsBackground = true,
                Name = "FretRun.ALSA.SpeakerOut",
                Priority = ThreadPriority.AboveNormal
            };
            _thread.Start();
        }

        public int SampleRate { get; }
        public bool IsPlaying => _isPlaying && !_isPaused;

        public static AlsaStereoOutput? TryStart(int sampleRate, StereoRenderCallback renderCallback)
        {
            if (!OperatingSystem.IsLinux() || !AlsaNative.IsAvailable())
            {
                return null;
            }

            IntPtr handle = IntPtr.Zero;
            try
            {
                if (AlsaNative.PcmOpen(out handle, "default", AlsaNative.StreamPlayback, 0) < 0 || handle == IntPtr.Zero)
                {
                    return null;
                }

                var cfg = AlsaNative.ConfigurePcm(handle, sampleRate, desiredChannels: 2, requestedPeriodFrames: 512, periodCount: 3);
                return new AlsaStereoOutput(handle, cfg, renderCallback);
            }
            catch
            {
                if (handle != IntPtr.Zero)
                {
                    try { AlsaNative.PcmClose(handle); } catch { }
                }

                return null;
            }
        }

        private void PumpLoop(IntPtr handle, AlsaPcmConfig cfg)
        {
            int periodFrames = Math.Max(64, cfg.PeriodFrames);
            int bps = AlsaPcmFormatHelper.GetBytesPerSample(cfg.Format);
            int frameBytes = cfg.Channels * bps;
            float[] stereo = new float[periodFrames * 2];
            byte[] rawOut = new byte[periodFrames * frameBytes];

            try
            {
                while (!_stopRequested)
                {
                    if (_dropRequested)
                    {
                        _dropRequested = false;
                        AlsaNative.PcmDrop(handle);
                        _needsPrepare = true;
                    }

                    if (_isPaused)
                    {
                        Thread.Sleep(10);
                        continue;
                    }

                    if (_needsPrepare)
                    {
                        _needsPrepare = false;
                        AlsaNative.PcmPrepare(handle);
                    }

                    stereo.AsSpan().Clear();
                    _renderCallback(stereo);

                    int encoded = AlsaPcmFormatHelper.EncodeStereoInterleaved(
                        stereo,
                        periodFrames,
                        cfg.Channels,
                        cfg.Format,
                        rawOut);

                    int offsetFrames = 0;
                    while (offsetFrames < encoded && !_stopRequested && !_isPaused)
                    {
                        nint written = AlsaNative.PcmWriteI(
                            handle,
                            ref rawOut[offsetFrames * frameBytes],
                            (nuint)(encoded - offsetFrames));

                        if (written < 0)
                        {
                            int err = (int)written;
                            if (err == AlsaNative.ErrAgain)
                            {
                                AlsaNative.PcmWait(handle, 20);
                                continue;
                            }

                            if (AlsaNative.PcmRecover(handle, err, silent: 1) < 0)
                            {
                                return;
                            }

                            continue;
                        }

                        if (written == 0)
                        {
                            AlsaNative.PcmWait(handle, 20);
                            continue;
                        }

                        offsetFrames += (int)written;
                    }
                }
            }
            finally
            {
                _isPlaying = false;
                try { AlsaNative.PcmDrop(handle); } catch { }
                try { AlsaNative.PcmClose(handle); } catch { }
            }
        }

        public void Play()
        {
            _isPaused = false;
        }

        public void Pause()
        {
            _isPaused = true;
            _dropRequested = true;
        }

        public void Stop()
        {
            _stopRequested = true;
            _isPaused = false;
            _isPlaying = false;

            var t = _thread;
            _thread = null;
            if (t is not null && t.IsAlive && t != Thread.CurrentThread)
            {
                t.Join(1000);
            }
        }

        public void Dispose() => Stop();
    }
}
