// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Audio;
using FretRun.Core;
using FretRun.Dsp;
using FretRun.Synth;

namespace FretRun.Engine;

/// <summary>
/// Standalone real-time song preview player: samples the selected song's guitar track
/// (via DemoGuitarSynth) and processes it LIVE through GuitarAmpEngine (pedals, amp head, cabinet IR, FX)
/// plus optional MeltySynth SoundFont backing track, outputting directly to PC speakers.
/// Supports Play / Pause / Stop / Seek and real-time preset/knob auditioning while listening!
/// </summary>
public sealed class SongPreviewPlayer : IDisposable
{
    private readonly int _sampleRate;
    private readonly bool _enableSpeakerOutput;
    private readonly GuitarAmpEngine _amp;
    private readonly BackingPlayer _backing;

    private float[] _guitarDi = [];
    private double _durationSec;
    private int _samplePos;
    private int _seekTarget = -1;
    private volatile bool _isPlaying;
    private volatile bool _isPaused;
    private volatile bool _loopEnabled;
    private volatile float _outputLevel;

    private IStereoAudioOutput? _speakerOut;

    public SongPreviewPlayer(int sampleRate = 48000, bool enableSpeakerOutput = true)
    {
        _sampleRate = sampleRate > 0 ? sampleRate : 48000;
        _enableSpeakerOutput = enableSpeakerOutput;
        _amp = new GuitarAmpEngine(_sampleRate)
        {
            MonitoringEnabled = true,
            MonitorVolume = 0.90f
        };
        _backing = new BackingPlayer(_sampleRate);
    }

    public bool IsPlaying => _isPlaying;
    public bool HasSpeakerOutput => _speakerOut is not null;
    public bool IsPaused => _isPaused;
    public bool LoopEnabled { get => _loopEnabled; set => _loopEnabled = value; }
    public double DurationSec => _durationSec;
    public double PositionSec
    {
        get
        {
            int target = Volatile.Read(ref _seekTarget);
            return (target >= 0 ? target : Volatile.Read(ref _samplePos)) / (double)_sampleRate;
        }
    }
    public float OutputLevel => _outputLevel;
    public GuitarAmpEngine AmpEngine => _amp;

    public event Action? PlaybackEnded;

    public void LoadSong(Song song, GuitarTonePreset preset, string? soundFontPath = null, bool enableBacking = true, float backingVolume = 0.55f)
    {
        Stop();

        _guitarDi = DemoGuitarSynth.RenderDemoPerformance(song, _sampleRate, speed: 1.0);
        _durationSec = _guitarDi.Length / (double)_sampleRate;
        Volatile.Write(ref _samplePos, 0);

        _amp.Reset();
        _amp.SetPreset(preset);

        _backing.Enabled = enableBacking;
        _backing.Volume = backingVolume;
        _backing.TryLoadSoundFont(soundFontPath ?? string.Empty);
        _backing.LoadMidi(song.BackingMidiBytes, song.BackingMidiTracks);
    }

    public void SetPreset(GuitarTonePreset preset) => _amp.SetPreset(preset);

    public void SetVolume(float volume) => _amp.MonitorVolume = Math.Clamp(volume, 0f, 1.5f);

    public void SetBackingAudio(bool enabled, float volume)
    {
        _backing.Enabled = enabled;
        _backing.Volume = volume;
    }

    public void SetBackingTrackMuted(int trackIndex, bool muted) => _backing.SetTrackMuted(trackIndex, muted);

    public void Play()
    {
        if (_guitarDi.Length == 0)
        {
            return;
        }

        if (_isPlaying && _isPaused)
        {
            _isPaused = false;
            if (_speakerOut is not null)
            {
                try { _speakerOut.Play(); } catch { }
            }

            return;
        }

        if (_isPlaying)
        {
            return;
        }

        if (Volatile.Read(ref _samplePos) >= _guitarDi.Length)
        {
            Volatile.Write(ref _samplePos, 0);
        }
        if (Volatile.Read(ref _samplePos) == 0) _backing.Seek(0.0);

        _isPaused = false;
        _isPlaying = true;

        if (_enableSpeakerOutput)
        {
            TryStartSpeakerOut();
        }
    }

    public void TogglePause()
    {
        if (!_isPlaying)
        {
            return;
        }

        _isPaused = !_isPaused;
        if (_speakerOut is not null)
        {
            try
            {
                if (_isPaused)
                {
                    _speakerOut.Pause();
                }
                else
                {
                    _speakerOut.Play();
                }
            }
            catch
            {
            }
        }
    }

    public void Seek(double seconds)
    {
        if (_guitarDi.Length == 0)
        {
            return;
        }

        int target = Math.Clamp((int)(seconds * _sampleRate), 0, Math.Max(0, _guitarDi.Length - 1));
        Volatile.Write(ref _seekTarget, target);
    }

    /// <summary>
    /// Renders one stereo interleaved block (used both by WASAPI speaker output and deterministic unit tests).
    /// </summary>
    public int RenderStereoBlock(Span<float> stereoOut)
    {
        stereoOut.Clear();
        if (!_isPlaying || _isPaused || _guitarDi.Length == 0)
        {
            _outputLevel = 0f;
            return stereoOut.Length;
        }

        int frames = stereoOut.Length / 2;
        int pos = Interlocked.Exchange(ref _seekTarget, -1);
        if (pos >= 0)
            _backing.Seek(pos / (double)_sampleRate);
        else
            pos = Volatile.Read(ref _samplePos);

        if (pos >= _guitarDi.Length)
        {
            if (_loopEnabled)
            {
                pos = 0;
                _backing.Seek(0.0);
            }
            else
            {
                _isPlaying = false;
                _outputLevel = 0f;
                PlaybackEnded?.Invoke();
                return stereoOut.Length;
            }
        }

        int avail = Math.Min(frames, _guitarDi.Length - pos);
        var diSlice = _guitarDi.AsSpan(pos, avail);
        var outSlice = stereoOut[..(avail * 2)];

        _backing.MixStereo(outSlice, isPaused: false);
        _amp.ProcessAndMixStereo(diSlice, outSlice);

        float peak = 0f;
        for (int i = 0; i < outSlice.Length; i++)
        {
            float a = MathF.Abs(outSlice[i]);
            if (a > peak) peak = a;
        }

        _outputLevel = peak;

        int nextPos = pos + avail;
        if (nextPos >= _guitarDi.Length && _loopEnabled)
        {
            nextPos = 0;
            _backing.Seek(0.0);
        }

        Volatile.Write(ref _samplePos, nextPos);
        return stereoOut.Length;
    }

    private void TryStartSpeakerOut()
    {
        StopSpeakerOut();
        _speakerOut = StereoAudioOutputFactory.TryCreateAndStart(_sampleRate, RenderStereoBlock);
    }

    private void StopSpeakerOut()
    {
        if (_speakerOut is not null)
        {
            try { _speakerOut.Stop(); } catch { }
            _speakerOut.Dispose();
            _speakerOut = null;
        }
    }

    public void Stop()
    {
        _isPlaying = false;
        _isPaused = false;
        _outputLevel = 0f;
        StopSpeakerOut();
        _backing.Stop();
        _amp.Reset();
        Volatile.Write(ref _seekTarget, -1);
        Volatile.Write(ref _samplePos, 0);
    }

    public void Dispose() => Stop();
}
