// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime;
using System.Threading.Channels;
using FretRun.Audio;
using FretRun.Core;
using FretRun.Dsp;
using FretRun.Synth;

namespace FretRun.Engine;

public sealed record RiffRepeaterConfig(
    bool Enabled = false,
    double LoopStartSec = 0.0,
    double LoopEndSec = 0.0,
    double InitialSpeed = 0.75,
    double SpeedStep = 0.05,
    double MaxSpeed = 1.0,
    double AccuracyToAdvancePct = 90.0);

public sealed record SessionConfig(
    AudioConfig Audio,
    JudgeOptions Judge,
    double Speed = 1.0,
    int DifficultyLevel = 5,
    bool DynamicDifficulty = false,
    bool MetronomeEnabled = true,
    float MetronomeVolume = 0.45f,
    bool BackingEnabled = true,
    float BackingVolume = 0.65f,
    string? SoundFontPath = null,
    RiffRepeaterConfig? RiffRepeater = null,
    bool GuitarMonitoringEnabled = true,
    float GuitarMonitorVolume = 0.85f,
    GuitarTonePreset? TonePreset = null,
    bool SynthesizeGuitar = false);

/// <summary>
/// Orchestrates live or virtual gameplay:
/// - Real-time audio callback (RT-safe, zero heap allocations) feeds SpscRingBuffer, mixes backing + metronome, and advances SongClock.
/// - Dedicated high-priority DSP/Judge thread drains the ring buffer in 128-sample hops, evaluates single notes,
///   chords (score-informed ChordVerifier), and techniques, and publishes JudgeEvents to a lock-free Channel for UI.
/// </summary>
public sealed class GameSession : IDisposable
{
    private readonly Song _song;
    private readonly SessionConfig _config;
    private readonly IAudioBackend _backend;
    private readonly SongClock _clock;
    private readonly SpscRingBuffer _inputRing;
    private GuitarDspPipeline _dsp;
    private GuitarAmpEngine _amp;
    private readonly BackingPlayer _backing;
    private Metronome _metronome;
    private readonly DemoGuitarTrack? _demoTrack;
    private readonly DynamicDifficultyTracker _difficultyTracker;
    private readonly Channel<JudgeEvent> _eventChannel;
    private readonly RtAudioProcessor _rtProcessor;
    private readonly object _judgeGate = new();

    private IReadOnlyList<ChartEvent> _activeEvents;
    private Judge _judge;
    private CancellationTokenSource? _cts;
    private Thread? _dspThread;
    private GCLatencyMode _previousGcMode;
    private volatile bool _isRunning;
    private volatile bool _inputMuted;
    private volatile float _inputPeakLevel;
    private double _currentSpeed;
    private int _repeaterLoopsCompleted;
    private int _transportBusy;

    // Track last chord verification / technique window
    private double _referencePluckStrength = 1.0;

    public GameSession(Song song, SessionConfig config, IAudioBackend backend)
    {
        _song = song ?? throw new ArgumentNullException(nameof(song));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));

        int sr = backend.SampleRate > 0 ? backend.SampleRate : config.Audio.SampleRate;
        _clock = new SongClock(sr);
        _currentSpeed = config.RiffRepeater is { Enabled: true } rr
            ? Math.Clamp(rr.InitialSpeed, 0.5, 1.0)
            : Math.Clamp(config.Speed, 0.5, 1.0);
        _clock.Speed = _currentSpeed;

        _inputRing = new SpscRingBuffer(65536);
        _dsp = new GuitarDspPipeline(sr);
        _amp = new GuitarAmpEngine(sr)
        {
            MonitoringEnabled = config.GuitarMonitoringEnabled,
            MonitorVolume = config.GuitarMonitorVolume
        };
        _amp.SetPreset(config.TonePreset ?? TonePresetLibrary.FindById(song.RecommendedPresetId));

        _backing = new BackingPlayer(sr)
        {
            Enabled = config.BackingEnabled,
            Volume = config.BackingVolume
        };
        if (!string.IsNullOrWhiteSpace(config.SoundFontPath))
        {
            _backing.TryLoadSoundFont(config.SoundFontPath);
        }

        _backing.LoadMidi(song.BackingMidiBytes, song.BackingMidiTracks);
        _backing.SetSpeed(_currentSpeed);

        _metronome = new Metronome(sr)
        {
            Enabled = config.MetronomeEnabled,
            Volume = config.MetronomeVolume
        };

        _difficultyTracker = new DynamicDifficultyTracker(song, config.DifficultyLevel);
        _activeEvents = config.SynthesizeGuitar ? song.Events : config.DynamicDifficulty
            ? _difficultyTracker.BuildAdaptiveChart(song)
            : DifficultyGenerator.GenerateLevel(song, config.DifficultyLevel);

        if (config.RiffRepeater is { Enabled: true } initRr && initRr.LoopEndSec > initRr.LoopStartSec)
        {
            var loopEvents = _activeEvents
                .Where(e => e.TimeSec >= initRr.LoopStartSec - 0.05 && e.TimeSec <= initRr.LoopEndSec + 0.05)
                .Select((e, idx) => e with { Index = idx })
                .ToList();
            if (loopEvents.Count > 0)
            {
                _activeEvents = loopEvents;
            }
        }

        if (config.SynthesizeGuitar)
            _demoTrack = new DemoGuitarTrack(_activeEvents, sr);
        _judge = new Judge(song, config.Judge, _activeEvents);
        _eventChannel = Channel.CreateUnbounded<JudgeEvent>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = true
        });

        _rtProcessor = new RtAudioProcessor(this);
    }

    public Song Song => _song;
    public SongClock Clock => _clock;
    public Judge Judge => _judge;
    public IReadOnlyList<ChartEvent> ActiveEvents => _activeEvents;
    public ChannelReader<JudgeEvent> Events => _eventChannel.Reader;
    public bool IsRunning => _isRunning;
    public bool IsDemo => _config.SynthesizeGuitar;
    public bool InputMuted => _inputMuted;
    public float InputPeakLevel => _inputPeakLevel;
    public double CurrentSpeed => Volatile.Read(ref _currentSpeed);
    public int RepeaterLoopsCompleted => Volatile.Read(ref _repeaterLoopsCompleted);
    public DynamicDifficultyTracker DifficultyTracker => _difficultyTracker;
    public GuitarAmpEngine AmpEngine => _amp;

    public void SetTonePreset(GuitarTonePreset preset) => _amp.SetPreset(preset);

    public void SetInputMuted(bool muted) => _inputMuted = muted;

    public void SetGuitarMonitoring(bool enabled, float volume)
    {
        _amp.MonitoringEnabled = enabled;
        _amp.MonitorVolume = Math.Clamp(volume, 0f, 1.5f);
    }

    public void SetBackingAudio(bool enabled, float volume)
    {
        _backing.Enabled = enabled;
        _backing.Volume = Math.Clamp(volume, 0f, 1.5f);
    }

    public void SetBackingTrackMuted(int trackIndex, bool muted) => _backing.SetTrackMuted(trackIndex, muted);

    public void SetMetronomeAudio(bool enabled, float volume)
    {
        _metronome.Enabled = enabled;
        _metronome.Volume = Math.Clamp(volume, 0f, 1.5f);
    }

    public event Action<SessionResult>? SessionFinished;

    public void Start()
    {
        if (_isRunning)
        {
            return;
        }

        _previousGcMode = GCSettings.LatencyMode;
        try
        {
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        }
        catch
        {
            // Ignore on runtimes that disallow changing latency mode.
        }

        double startSec = _config.RiffRepeater is { Enabled: true } rr ? rr.LoopStartSec : 0.0;
        _clock.Reset(startSec);
        _lastHitMidi = null;
        _backing.Seek(startSec);
        _metronome.Reset();
        _dsp.Reset();
        _inputRing.Clear();
        if (startSec > 0.0 && _backend is FileBackend fbStart)
        {
            fbStart.SeekSeconds(startSec / Math.Max(0.25, CurrentSpeed));
        }

        _cts = new CancellationTokenSource();
        _isRunning = true;

        var token = _cts.Token;
        _dspThread = new Thread(() => DspLoop(token))
        {
            IsBackground = true,
            Name = "FretRun.DspJudge",
            Priority = ThreadPriority.Highest
        };
        // Some devices report their actual sample rate only after opening the stream.
        Volatile.Write(ref _transportBusy, 1);
        try
        {
            _backend.Start(_config.Audio, _rtProcessor);
            int sampleRate = _backend.SampleRate;
            if (sampleRate > 0 && sampleRate != _clock.SampleRate)
            {
                _clock.SampleRate = sampleRate;
                _dsp = new GuitarDspPipeline(sampleRate);
                var preset = _amp.CurrentPreset;
                _amp = new GuitarAmpEngine(sampleRate)
                {
                    MonitoringEnabled = _amp.MonitoringEnabled,
                    MonitorVolume = _amp.MonitorVolume
                };
                _amp.SetPreset(preset);
                _backing.SetSampleRate(sampleRate);
                _backing.Seek(startSec);
                _metronome = new Metronome(sampleRate)
                {
                    Enabled = _metronome.Enabled,
                    Volume = _metronome.Volume
                };
            }
            _rtProcessor.ResetWaitTransition();
            _dspThread.Start();
        }
        finally
        {
            Volatile.Write(ref _transportBusy, 0);
        }
    }

    /// <summary>
    /// Runs a FileBackend session synchronously to completion in deterministic offline mode.
    /// Used by automated E2E tests.
    /// </summary>
    public SessionResult RunOfflineToCompletion(FileBackend fileBackend)
    {
        double startSec = _config.RiffRepeater is { Enabled: true } rr ? rr.LoopStartSec : 0.0;
        _clock.Reset(startSec);
        _dsp.Reset();
        _inputRing.Clear();
        _isRunning = true;

        var hop = new float[_dsp.HopSize];
        long dspSamplePos = 0;
        var emitted = new List<JudgeEvent>(8);

        var offlineProc = new OfflineDirectProcessor(this, () =>
        {
            while (_inputRing.AvailableRead >= hop.Length)
            {
                _inputRing.Read(hop);
                ProcessDspHop(hop, dspSamplePos, emitted);
                dspSamplePos += hop.Length;
            }
        });

        fileBackend.RunSynchronously(offlineProc);

        // Drain any remaining samples.
        while (_inputRing.AvailableRead >= hop.Length)
        {
            _inputRing.Read(hop);
            ProcessDspHop(hop, dspSamplePos, emitted);
            dspSamplePos += hop.Length;
        }

        _isRunning = false;
        var remaining = new List<JudgeEvent>();
        var result = FinishJudging(remaining);
        foreach (var ev in remaining)
        {
            _eventChannel.Writer.TryWrite(ev);
        }

        SessionFinished?.Invoke(result);
        return result;
    }

    public void SetPaused(bool paused)
    {
        _clock.IsPaused = paused;
        if (_backend is FileBackend fb)
        {
            fb.IsPaused = paused;
        }
    }

    public void SetSpeed(double speed)
    {
        double clamped = Math.Clamp(speed, 0.5, 1.0);
        Volatile.Write(ref _currentSpeed, clamped);
    }

    private double ApplyBlockSpeed()
    {
        double speed = CurrentSpeed;
        if (_clock.Speed != speed)
        {
            _clock.Speed = speed;
            _backing.SetSpeed(speed);
        }
        return speed;
    }

    /// <summary>
    /// Jumps playback (clock, backing synth, demo audio, and judge) directly to the given song timestamp (e.g. a selected section).
    /// </summary>
    public void SeekToSeconds(double seconds)
    {
        double clamped = Math.Clamp(seconds, 0.0, Math.Max(0.0, _song.DurationSec));
        lock (_judgeGate)
        {
            _judge.SeekToTime(clamped);
            Reposition(clamped);
        }
    }

    private void Reposition(double seconds)
    {
        // MIDI fast-forward must not race the audio callback or advance the chart.
        // Only the control/DSP thread waits. The callback emits silence while seeking.
        var wait = new SpinWait();
        while (Interlocked.CompareExchange(ref _transportBusy, 1, 0) != 0) wait.SpinOnce();
        try
        {
            _pendingChordIdx = -1;
            _deadNoteConsumedOnsetSample = -1;
            _lastHitMidi = null;
            _inputRing.Clear();
            _dsp.Reset();
            _amp.Reset();
            _metronome.Reset();
            _rtProcessor.ResetWaitTransition();
            _clock.IsWaiting = false;
            _backing.Seek(seconds);
            _clock.SeekToSeconds(seconds);
            if (_backend is FileBackend { IsRealTime: true } fb)
                fb.SeekSeconds(seconds / CurrentSpeed);
        }
        finally
        {
            Volatile.Write(ref _transportBusy, 0);
        }
    }

    public SessionResult Stop()
    {
        if (!_isRunning && _cts is null)
        {
            return _judge.BuildResultSnapshot();
        }

        _isRunning = false;
        _backend.Stop();
        _backing.Stop();
        _amp.Reset();

        _cts?.Cancel();
        if (_dspThread is not null && _dspThread.IsAlive && _dspThread != Thread.CurrentThread)
        {
            _dspThread.Join(1000);
        }

        _cts?.Dispose();
        _cts = null;
        _dspThread = null;

        try
        {
            GCSettings.LatencyMode = _previousGcMode;
        }
        catch
        {
        }

        var remaining = new List<JudgeEvent>();
        var result = FinishJudging(remaining);
        foreach (var ev in remaining)
        {
            _eventChannel.Writer.TryWrite(ev);
        }

        SessionFinished?.Invoke(result);
        return result;
    }

    private SessionResult FinishJudging(List<JudgeEvent> remaining)
    {
        if (!IsDemo) return _judge.FinalizeSession(remaining);

        _judge.AdvanceDemoTime(_clock.Seconds, remaining);
        return _judge.BuildResultSnapshot();
    }

    private void DspLoop(CancellationToken token)
    {
        float[] hop = new float[_dsp.HopSize];
        long dspSamplePos = 0;
        var emitted = new List<JudgeEvent>(8);

        while (!token.IsCancellationRequested && _isRunning)
        {
            if (_inputRing.AvailableRead >= hop.Length)
            {
                lock (_judgeGate)
                {
                    if (_inputRing.AvailableRead < hop.Length) continue;
                    _inputRing.Read(hop);
                    ProcessDspHop(hop, dspSamplePos, emitted);
                    dspSamplePos += hop.Length;
                }
            }
            else
            {
                Thread.Sleep(1);
            }
        }
    }

    private void ProcessDspHop(float[] hop, long dspSamplePos, List<JudgeEvent> emitted)
    {
        // Queued input during a wait does not advance the song clock.
        double queuedSec = _clock.IsWaiting ? 0.0 : (_inputRing.AvailableRead / (double)_dsp.SampleRate) * CurrentSpeed;
        double songTimeSec = Math.Max(0.0, _clock.Seconds - queuedSec);
        if (IsDemo)
        {
            emitted.Clear();
            _judge.AdvanceDemoTime(songTimeSec, emitted);
            PublishJudgementsAndAdvanceSession(songTimeSec, emitted);
            return;
        }

        _clock.IsWaiting = _judge.ShouldWaitAt(_clock.Seconds);

        // Riff Repeater loop boundary check.
        if (_config.RiffRepeater is { Enabled: true } rr && rr.LoopEndSec > rr.LoopStartSec && songTimeSec >= rr.LoopEndSec)
        {
            HandleRiffRepeaterLoopBoundary(rr);
            return;
        }

        bool waitingForPitch = _clock.IsWaiting
            && _judge.GetNextUnjudgedEvent() is { IsChord: false, IsDeadNoteEvent: false };
        _dsp.ProcessHop(hop, dspSamplePos, out bool hasOnset, out var onset, out bool hasConfirmed, out var confirmed,
            acceptSoftAttacks: waitingForPitch);

        // If an onset lands near a chord event, schedule chord verification ~105 ms after onset
        // so all strummed strings have settled.
        if (hasOnset)
        {
            double onsetSongTime = MapSampleToSongSeconds(onset.SamplePos, dspSamplePos + hop.Length, songTimeSec);
            double compSec = onsetSongTime - (_config.Judge.InputLatencyOffsetMs / 1000.0);
            int candIdx = _judge.FindCandidateIndex(compSec, includeChords: true);
            if (candIdx >= 0 && _activeEvents[candIdx].IsDeadNoteEvent)
            {
                if (_pendingChordIdx >= 0 && _pendingChordIdx != candIdx)
                {
                    VerifyPendingChord();
                }

                var deadEv = _judge.EvaluateDeadNoteHit(onsetSongTime, candIdx);
                if (deadEv.HasValue)
                {
                    _deadNoteConsumedOnsetSample = onset.SamplePos;
                    _eventChannel.Writer.TryWrite(deadEv.Value);
                }
            }
            else if (candIdx >= 0 && _activeEvents[candIdx].IsChord)
            {
                // If another chord was still pending verification (fast repeated chord strums),
                // verify it immediately before switching to the new chord so it is never dropped!
                if (_pendingChordIdx >= 0 && _pendingChordIdx != candIdx)
                {
                    VerifyPendingChord();
                }

                // Do not overwrite an already-pending verification for the same chord (e.g. second onset mid-strum).
                if (_pendingChordIdx != candIdx)
                {
                    _pendingChordIdx = candIdx;
                    _pendingChordOnsetSongSec = onsetSongTime;
                    // Wait ~105 ms after onset and analyze a 3072-sample (64 ms) window [onset+41ms .. onset+105ms],
                    // cleanly excluding both the previous chord's tail and the full 6-string strum transient.
                    // Note: timing error is still judged using onsetSongTime!
                    _pendingChordVerifyAtSample = onset.SamplePos + (int)(_dsp.SampleRate * 0.105);
                }
            }
        }
        else if (_dsp.OnsetDetector.HasSoftPercussivePeak)
        {
            var softOnset = _dsp.OnsetDetector.SoftPercussivePeak;
            double onsetSongTime = MapSampleToSongSeconds(softOnset.SamplePos, dspSamplePos + hop.Length, songTimeSec);
            double compSec = onsetSongTime - (_config.Judge.InputLatencyOffsetMs / 1000.0);
            int candIdx = _judge.FindCandidateIndex(compSec, includeChords: true);
            if (candIdx >= 0 && _activeEvents[candIdx].IsDeadNoteEvent)
            {
                if (_pendingChordIdx >= 0 && _pendingChordIdx != candIdx)
                {
                    VerifyPendingChord();
                }

                var deadEv = _judge.EvaluateDeadNoteHit(onsetSongTime, candIdx);
                if (deadEv.HasValue)
                {
                    _dsp.OnsetDetector.AcknowledgeOnset(softOnset.SamplePos);
                    _deadNoteConsumedOnsetSample = softOnset.SamplePos;
                    _eventChannel.Writer.TryWrite(deadEv.Value);
                }
            }
        }

        // Check pending chord verification maturation.
        if (_pendingChordIdx >= 0 && (dspSamplePos + hop.Length) >= _pendingChordVerifyAtSample)
        {
            VerifyPendingChord();
        }

        // Confirmed monophonic note evaluation.
        if (hasConfirmed && confirmed.PitchHz > 0f && confirmed.OnsetSamplePos != _deadNoteConsumedOnsetSample)
        {
            double onsetSongTime = MapSampleToSongSeconds(confirmed.OnsetSamplePos, dspSamplePos + hop.Length, songTimeSec);
            double compSec = onsetSongTime - (_config.Judge.InputLatencyOffsetMs / 1000.0);
            int candIdx = _judge.FindCandidateIndex(compSec, includeChords: true);

            // Skip monophonic evaluation if the nearest candidate is a chord handled by ChordVerifier.
            if (candIdx < 0 || (!_activeEvents[candIdx].IsChord
                && (_activeEvents[candIdx].PrimaryMidi != _lastHitMidi || _dsp.HasNewAttack(confirmed.OnsetSamplePos))))
            {
                string? techFeedback = null;
                if (candIdx >= 0 && _config.Judge.EnableTechniques && _activeEvents[candIdx].Notes.Length == 1)
                {
                    var targetNote = _activeEvents[candIdx].Notes[0];
                    if (targetNote.HasTechnique(Technique.HammerOn))
                    {
                        var tr = TechniqueAnalyzer.Evaluate(Technique.HammerOn, targetNote.Midi, [], attackStrength: confirmed.Strength, referencePluckStrength: (float)_referencePluckStrength);
                        techFeedback = tr.Description;
                    }
                    else if (targetNote.HasTechnique(Technique.PullOff))
                    {
                        var tr = TechniqueAnalyzer.Evaluate(Technique.PullOff, targetNote.Midi, [], attackStrength: confirmed.Strength, referencePluckStrength: (float)_referencePluckStrength);
                        techFeedback = tr.Description;
                    }
                    else
                    {
                        _referencePluckStrength = 0.85 * _referencePluckStrength + 0.15 * Math.Max(0.5, confirmed.Strength);
                    }
                }

                var judgeEv = _judge.EvaluateMonophonicHit(onsetSongTime, confirmed.PitchHz, confirmed.PitchConfidence, techFeedback);
                if (judgeEv.HasValue)
                {
                    if (judgeEv.Value.Grade is HitGrade.Perfect or HitGrade.Good or HitGrade.Ok)
                        _lastHitMidi = _activeEvents[candIdx].PrimaryMidi;
                    _eventChannel.Writer.TryWrite(judgeEv.Value);
                }
            }
        }

        // Leave time to confirm a pitch or chord after an attack near the end of the OK window.
        emitted.Clear();
        double confirmationSec = (_pendingChordIdx >= 0 ? 0.14 : 0.045) * CurrentSpeed;
        double latencySec = Math.Max(0.0, _config.Judge.InputLatencyOffsetMs / 1000.0);
        double expireClockSec = songTimeSec - confirmationSec - latencySec;
        _judge.AdvanceTime(expireClockSec, emitted);
        _clock.IsWaiting = _judge.ShouldWaitAt(_clock.Seconds);
        PublishJudgementsAndAdvanceSession(songTimeSec, emitted);
    }

    private void PublishJudgementsAndAdvanceSession(double songTimeSec, List<JudgeEvent> emitted)
    {
        for (int i = 0; i < emitted.Count; i++)
        {
            _eventChannel.Writer.TryWrite(emitted[i]);
        }

        if (_config.RiffRepeater is { Enabled: true } rr)
        {
            if (IsDemo && rr.LoopEndSec > rr.LoopStartSec && songTimeSec >= rr.LoopEndSec)
                HandleRiffRepeaterLoopBoundary(rr);
        }
        else if ((IsDemo || !_config.Judge.WaitMode) && songTimeSec >= _song.DurationSec + 0.5)
        {
            _isRunning = false;
        }
    }

    private int _pendingChordIdx = -1;
    private double _pendingChordOnsetSongSec;
    private long _pendingChordVerifyAtSample;
    private long _deadNoteConsumedOnsetSample = -1;
    private int? _lastHitMidi;

    private void VerifyPendingChord()
    {
        if (_pendingChordIdx < 0 || _pendingChordIdx >= _activeEvents.Count)
        {
            _pendingChordIdx = -1;
            return;
        }

        var chordEv = _activeEvents[_pendingChordIdx];
        if (chordEv.IsDeadNoteEvent)
        {
            var deadEv = _judge.EvaluateDeadNoteHit(_pendingChordOnsetSongSec, _pendingChordIdx);
            if (deadEv.HasValue)
            {
                _eventChannel.Writer.TryWrite(deadEv.Value);
            }

            _pendingChordIdx = -1;
            return;
        }

        // Exclude muted ('x') strings in mixed chords (e.g. octave shapes like 5-x-7) so
        // ChordVerifier only checks pitched strings.
        Span<int> pitchedIndices = stackalloc int[Math.Min(chordEv.Notes.Length, 12)];
        Span<int> expectedMidiBuf = stackalloc int[Math.Min(chordEv.Notes.Length, 12)];
        int pitchedCount = 0;
        for (int i = 0; i < chordEv.Notes.Length && pitchedCount < expectedMidiBuf.Length; i++)
        {
            if (!chordEv.Notes[i].IsDeadNote)
            {
                pitchedIndices[pitchedCount] = i;
                expectedMidiBuf[pitchedCount] = chordEv.Notes[i].Midi;
                pitchedCount++;
            }
        }

        var expectedMidi = expectedMidiBuf[..pitchedCount];
        var ver = _dsp.VerifyRecentChord(expectedMidi, windowSamples: 3072);
        if (!ver.IsMatch && _judge.Options.ForgiveWrongTuning)
        {
            var relaxed = ChordVerifyOptions.Relaxed;
            var relaxedNative = _dsp.VerifyRecentChord(expectedMidi, relaxed, windowSamples: 3072);
            if (relaxedNative.IsMatch)
            {
                ver = relaxedNative;
            }
            else
            {
                Span<int> altMidi = stackalloc int[expectedMidi.Length];
                var candidates = _judge.GetCandidateAlternateTunings();
                ChordVerification bestAlt = ver;
                Tuning? bestTuning = null;

                for (int t = 0; t < candidates.Count; t++)
                {
                    var tuning = candidates[t];
                    bool hasDifferent = false;
                    for (int i = 0; i < expectedMidi.Length; i++)
                    {
                        var note = chordEv.Notes[pitchedIndices[i]];
                        if (_judge.TryGetTuningMidi(tuning, note, out int mapped))
                        {
                            altMidi[i] = mapped;
                            hasDifferent = true;
                        }
                        else
                        {
                            altMidi[i] = expectedMidi[i];
                        }
                    }

                    if (!hasDifferent)
                    {
                        continue;
                    }

                    var altVer = _dsp.VerifyRecentChord(altMidi, relaxed, windowSamples: 3072);
                    if (altVer.IsMatch && (!bestAlt.IsMatch || altVer.Score > bestAlt.Score))
                    {
                        bestAlt = altVer;
                        bestTuning = tuning;
                    }
                }

                if (bestAlt.IsMatch && bestTuning is not null)
                {
                    _judge.RecordMatchedTuning(bestTuning);
                    ver = bestAlt;
                }
                else if (chordEv.Notes.Length <= 3)
                {
                    // Fallback for heavily palm-muted or root-dominant power chords/dyads in Beginner/Normal.
                    var pitch = _dsp.EstimateRecentPitch(2048);
                    if (pitch.Hz > 0f && pitch.Confidence >= 0.65f && _judge.IsEventPitchMatch(pitch.Hz, chordEv))
                    {
                        ver = new ChordVerification(pitch.Confidence, 1, expectedMidi.Length, 0f, true);
                    }
                }
            }
        }

        var judgeEv = _judge.EvaluateChordHit(_pendingChordOnsetSongSec, _pendingChordIdx, ver);
        if (judgeEv.HasValue)
        {
            _eventChannel.Writer.TryWrite(judgeEv.Value);
        }

        _pendingChordIdx = -1;
    }

    private double MapSampleToSongSeconds(long eventSample, long currentDspSample, double currentSongSec)
    {
        if (_clock.IsWaiting)
            return _clock.Seconds + (_config.Judge.InputLatencyOffsetMs / 1000.0);

        double deltaAudioSec = (currentDspSample - eventSample) / (double)_dsp.SampleRate;
        return Math.Max(0.0, currentSongSec - deltaAudioSec * CurrentSpeed);
    }

    private void HandleRiffRepeaterLoopBoundary(RiffRepeaterConfig rr)
    {
        var snap = IsDemo ? _judge.BuildResultSnapshot() : _judge.FinalizeSession();
        Interlocked.Increment(ref _repeaterLoopsCompleted);

        if (snap.AccuracyPercent >= rr.AccuracyToAdvancePct)
        {
            double nextSpeed = Math.Min(rr.MaxSpeed, CurrentSpeed + rr.SpeedStep);
            SetSpeed(nextSpeed);
        }

        // Dynamic difficulty update for sections inside the loop.
        if (_config.DynamicDifficulty && !IsDemo)
        {
            foreach (var sec in snap.Sections)
            {
                if (sec.TotalNotes > 0)
                {
                    _difficultyTracker.UpdateSectionPerformance(sec.SectionName, sec.AccuracyPercent);
                }
            }

            _activeEvents = _difficultyTracker.BuildAdaptiveChart(_song);
        }

        // Filter events inside the loop window and reset judge for the next pass.
        var loopEvents = _activeEvents
            .Where(e => e.TimeSec >= rr.LoopStartSec - 0.05 && e.TimeSec <= rr.LoopEndSec + 0.05)
            .Select((e, idx) => e with { Index = idx })
            .ToList();

        _judge = new Judge(_song, _config.Judge, loopEvents.Count > 0 ? loopEvents : _activeEvents);
        Reposition(rr.LoopStartSec);
    }

    private (double Bpm, int BeatsPerMeasure) GetTempoAt(double songSec)
    {
        var map = _song.TempoMap;
        if (map.Count == 0)
        {
            return (120.0, 4);
        }

        int idx = 0;
        for (int i = map.Count - 1; i >= 0; i--)
        {
            if (map[i].TimeSec <= songSec)
            {
                idx = i;
                break;
            }
        }

        return (map[idx].Bpm, map[idx].Numerator);
    }

    public void Dispose()
    {
        Stop();
    }

    // RT-SAFE audio callback: zero heap allocations, zero locks, zero LINQ.
    private sealed class RtAudioProcessor(GameSession session) : IAudioProcessor
    {
        private readonly float[] _demoBuffer = session._demoTrack is null ? [] : new float[8192];
        private int _waitFadeFrames;
        private bool _wasWaiting;
        private int _waitFadeRemaining;
        private float _previousLeft;
        private float _previousRight;
        private float _fadeFromLeft;
        private float _fadeFromRight;

        public void ResetWaitTransition()
        {
            _waitFadeFrames = Math.Max(1, session._clock.SampleRate * 8 / 1000);
            _wasWaiting = false;
            _waitFadeRemaining = 0;
            _previousLeft = _previousRight = 0f;
        }

        public void Process(ReadOnlySpan<float> input, Span<float> output, long samplePos)
        {
            if (Interlocked.CompareExchange(ref session._transportBusy, 1, 0) != 0)
            {
                output.Clear();
                return;
            }
            try
            {
                while (input.Length > 8192)
                {
                    ProcessBlock(input[..8192], output[..16384]);
                    input = input[8192..];
                    output = output[16384..];
                }
                ProcessBlock(input, output);
            }
            finally
            {
                Volatile.Write(ref session._transportBusy, 0);
            }
        }

        private void ProcessBlock(ReadOnlySpan<float> input, Span<float> output)
        {
            // Apply speed once at the block boundary, including changes made mid-note.
            double speed = session.ApplyBlockSpeed();
            double songSec = session._clock.Seconds;
            bool clockPaused = session._clock.IsPaused;
            bool waiting = session._clock.IsWaiting;
            bool muted = session._inputMuted || clockPaused;
            if (!clockPaused && session._demoTrack is { } demo)
            {
                var buffer = _demoBuffer.AsSpan(0, input.Length);
                demo.Render(buffer, songSec, speed);
                input = buffer;
            }
            if (!muted)
            {
                float peak = 0f;
                for (int i = 0; i < input.Length; i++)
                {
                    float a = MathF.Abs(input[i]);
                    if (a > peak)
                    {
                        peak = a;
                    }
                }

                session._inputPeakLevel = peak;
            }
            else
            {
                session._inputPeakLevel = 0f;
            }

            output.Clear();
            if (clockPaused)
            {
                // Completely silent while user paused playback.
                ResetWaitTransition();
                return;
            }

            // Keep the judge and end-of-song check advancing even with input muted.
            session._clock.AdvanceSamples(input.Length, waiting);
            session._inputRing.Write(muted ? output[..input.Length] : input);
            session._backing.MixStereo(output, waiting);

            if (!waiting)
            {
                var (bpm, beats) = session.GetTempoAt(songSec);
                session._metronome.MixStereo(output, songSec, bpm, beats, speed);
            }
            else if (!_wasWaiting)
            {
                session._metronome.CancelCurrentClick();
            }

            if (session._config.Judge.WaitMode)
                SmoothWaitTransition(output, waiting);

            // Real-time guitar amp + pedals + cabinet IR + FX output to speakers (RT-safe, zero allocations).
            // Notice: _inputRing above already received the clean raw DI signal so distortion/reverb never hurts recognition!
            if (!muted)
            {
                session._amp.ProcessAndMixStereo(input, output);
            }
        }

        private void SmoothWaitTransition(Span<float> output, bool waiting)
        {
            if (output.IsEmpty) return;

            if (waiting != _wasWaiting)
            {
                _wasWaiting = waiting;
                _waitFadeRemaining = _waitFadeFrames;
                _fadeFromLeft = _previousLeft;
                _fadeFromRight = _previousRight;
            }

            // Fade from the previous output sample while leaving the backing sequencer frozen.
            for (int i = 0; i < output.Length && _waitFadeRemaining > 0; i += 2)
            {
                float previousWeight = (float)_waitFadeRemaining-- / _waitFadeFrames;
                output[i] = output[i] * (1f - previousWeight) + _fadeFromLeft * previousWeight;
                output[i + 1] = output[i + 1] * (1f - previousWeight) + _fadeFromRight * previousWeight;
            }

            _previousLeft = output[^2];
            _previousRight = output[^1];
        }
    }

    private sealed class OfflineDirectProcessor(GameSession session, Action drainDsp) : IAudioProcessor
    {
        public void Process(ReadOnlySpan<float> input, Span<float> output, long samplePos)
        {
            session.ApplyBlockSpeed();
            session._inputRing.Write(input);
            session._clock.AdvanceSamples(input.Length);
            output.Clear();
            drainDsp();
        }
    }
}
