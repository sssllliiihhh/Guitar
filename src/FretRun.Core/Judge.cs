// SPDX-License-Identifier: GPL-3.0-or-later

namespace FretRun.Core;

/// <summary>
/// Evaluates played notes and chords against a normalized Song chart.
/// Supports timing windows, pitch tolerance, octave forgiveness, chord verification,
/// Wait mode, technique verification, combo tracking, and per-measure/section statistics.
/// </summary>
public sealed class Judge
{
    private static readonly Tuning[] AlternateTunings =
    [
        Tuning.EStandard,
        Tuning.DropD,
        Tuning.EbStandard,
        Tuning.DStandard,
        Tuning.DropDb,
        Tuning.DropC,
        new([37, 42, 47, 52, 56, 61], 0, "C# Standard"),
        new([36, 41, 46, 51, 55, 60], 0, "C Standard"),
        new([35, 42, 47, 52, 56, 61], 0, "Drop B"),
        Tuning.OpenG,
        Tuning.Dadgad
    ];

    private readonly Song _song;
    private readonly IReadOnlyList<ChartEvent> _events;
    private readonly JudgeOptions _options;
    private readonly bool[] _judged;
    private readonly HitGrade?[] _grades;
    private readonly int[] _tuningVotes = new int[AlternateTunings.Length];
    private Tuning? _detectedPlayerTuning;

    private int _combo;
    private int _maxCombo;
    private int _perfectCount;
    private int _goodCount;
    private int _okCount;
    private int _missCount;
    private int _wrongCount;
    private int _extraOnsets;
    private int _nextUnjudgedIndex;

    public Judge(Song song, JudgeOptions? options = null, IReadOnlyList<ChartEvent>? filteredEvents = null)
    {
        _song = song ?? throw new ArgumentNullException(nameof(song));
        _events = filteredEvents ?? song.Events;
        _options = options ?? new JudgeOptions();
        _judged = new bool[_events.Count];
        _grades = new HitGrade?[_events.Count];
        _detectedPlayerTuning = _options.PlayerTuning;
    }

    /// <summary>Score in hundredths of a percentage point (10000 is 100%).</summary>
    public int Score => (int)Math.Round(AccuracyPercent * 100);
    public int FailedCount => _missCount + _wrongCount;
    public double AccuracyPercent => AccuracyFromFailures(_events.Count, FailedCount);
    public int Combo => _combo;
    public int MaxCombo => _maxCombo;
    public int Multiplier => ComputeMultiplier(_combo);
    public int ExtraOnsets => _extraOnsets;
    public IReadOnlyList<ChartEvent> ActiveEvents => _events;
    public JudgeOptions Options => _options;
    public Tuning? DetectedPlayerTuning => _detectedPlayerTuning;

    public static int ComputeMultiplier(int combo) => combo switch
    {
        >= 30 => 4,
        >= 20 => 3,
        >= 10 => 2,
        _ => 1
    };

    internal static double AccuracyFromFailures(int total, int failed) =>
        total > 0 ? (total - failed) * 100.0 / total : 100.0;

    /// <summary>
    /// Returns the next unjudged event that Wait Mode should pause before, if any.
    /// </summary>
    public ChartEvent? GetNextUnjudgedEvent()
    {
        AdvancePointer();
        return _nextUnjudgedIndex < _events.Count ? _events[_nextUnjudgedIndex] : null;
    }

    /// <summary>
    /// Returns true if Wait Mode should freeze playback right now waiting for the player.
    /// </summary>
    public bool ShouldWaitAt(double currentSongSeconds)
    {
        if (!_options.WaitMode)
        {
            return false;
        }

        var next = GetNextUnjudgedEvent();
        if (next is null)
        {
            return false;
        }

        // Pause just as the note reaches the strike line.
        return currentSongSeconds >= next.TimeSec;
    }

    /// <summary>
    /// Repositions playback without changing the recorded attempt for any note.
    /// Unplayed notes count as missed when a live run finishes.
    /// </summary>
    public void SeekToTime(double songSeconds)
    {
        _nextUnjudgedIndex = 0;
        _combo = 0;
        for (int i = 0; i < _events.Count; i++)
        {
            if (_events[i].TimeSec < songSeconds - 0.05)
            {
                _judged[i] = true;
                _nextUnjudgedIndex = i + 1;
            }
            else
            {
                _judged[i] = false;
            }
        }
    }

    /// <summary>Credits scheduled demo notes using the same clock that drives the guitar sampler.</summary>
    public void AdvanceDemoTime(double songSeconds, List<JudgeEvent> emitted)
    {
        AdvancePointer();
        while (_nextUnjudgedIndex < _events.Count && _events[_nextUnjudgedIndex].TimeSec <= songSeconds)
        {
            int index = _nextUnjudgedIndex;
            var note = _events[index];
            emitted.Add(RecordResult(index, HitGrade.Perfect, 0, note.IsDeadNoteEvent ? null : note.PrimaryMidi, null));
        }
    }

    /// <summary>
    /// Marks any events whose OK window has passed as Miss (disabled in Wait Mode).
    /// </summary>
    public void AdvanceTime(double currentSongSeconds, List<JudgeEvent> emitted)
    {
        if (_options.WaitMode)
        {
            return;
        }

        double missThresholdSec = _options.OkWindowMs / 1000.0;
        AdvancePointer();

        for (int i = _nextUnjudgedIndex; i < _events.Count; i++)
        {
            if (_judged[i])
            {
                continue;
            }

            double deltaSec = currentSongSeconds - _events[i].TimeSec;
            if (deltaSec > missThresholdSec)
            {
                var ev = RecordResult(i, HitGrade.Miss, deltaSec * 1000.0, null, null);
                emitted.Add(ev);
            }
            else
            {
                break;
            }
        }
    }

    /// <summary>
    /// Attempts to match a detected monophonic note onset + confirmed pitch against the nearest unjudged event.
    /// </summary>
    public JudgeEvent? EvaluateMonophonicHit(
        double onsetSongSeconds,
        float detectedHz,
        float confidence,
        string? techniqueFeedback = null)
    {
        double compensatedSec = onsetSongSeconds - (_options.InputLatencyOffsetMs / 1000.0);
        int candidateIdx = FindCandidateIndex(compensatedSec, includeChords: false);

        if (candidateIdx < 0)
        {
            _extraOnsets++;
            return null;
        }

        var target = _events[candidateIdx];
        double timingErrMs = _options.WaitMode ? 0.0 : (compensatedSec - target.TimeSec) * 1000.0;

        if (target.IsDeadNoteEvent)
        {
            HitGrade deadGrade = _options.WaitMode ? HitGrade.Perfect : GradeTiming(Math.Abs(timingErrMs));
            return RecordResult(candidateIdx, deadGrade, timingErrMs, null, techniqueFeedback ?? "X");
        }

        if (detectedHz <= 0f || confidence <= 0f)
        {
            if (_options.WaitMode)
            {
                return null;
            }

            return RecordResult(candidateIdx, HitGrade.WrongNote, timingErrMs, null, techniqueFeedback);
        }

        int detectedMidi = (int)Math.Round(MusicTheory.HzToMidi(detectedHz));
        bool pitchOk = IsEventPitchMatch(detectedHz, target);

        if (!pitchOk)
        {
            if (_options.WaitMode)
            {
                // In Wait Mode, do not consume the note on a wrong pitch so the learner can retry.
                return new JudgeEvent(candidateIdx, HitGrade.WrongNote, timingErrMs, detectedMidi, 0, _combo, Multiplier, techniqueFeedback);
            }

            return RecordResult(candidateIdx, HitGrade.WrongNote, timingErrMs, detectedMidi, techniqueFeedback);
        }

        HitGrade grade = _options.WaitMode ? HitGrade.Perfect : GradeTiming(Math.Abs(timingErrMs));
        return RecordResult(candidateIdx, grade, timingErrMs, detectedMidi, techniqueFeedback);
    }

    /// <summary>
    /// Evaluates a percussive dead/muted note ('x') or muted strum ('x-x-x') purely by onset timing.
    /// </summary>
    public JudgeEvent? EvaluateDeadNoteHit(
        double onsetSongSeconds,
        int targetEventIndex,
        string? techniqueFeedback = "X")
    {
        if ((uint)targetEventIndex >= (uint)_events.Count || _judged[targetEventIndex])
        {
            return null;
        }

        var target = _events[targetEventIndex];
        double compensatedSec = onsetSongSeconds - (_options.InputLatencyOffsetMs / 1000.0);
        double timingErrMs = _options.WaitMode ? 0.0 : (compensatedSec - target.TimeSec) * 1000.0;

        if (!_options.WaitMode && Math.Abs(timingErrMs) > _options.OkWindowMs)
        {
            return null;
        }

        HitGrade grade = _options.WaitMode ? HitGrade.Perfect : GradeTiming(Math.Abs(timingErrMs));
        return RecordResult(targetEventIndex, grade, timingErrMs, null, techniqueFeedback);
    }

    /// <summary>
    /// Evaluates a score-informed chord verification result at the given onset time.
    /// </summary>
    public JudgeEvent? EvaluateChordHit(
        double onsetSongSeconds,
        int targetEventIndex,
        ChordVerification verification,
        string? techniqueFeedback = null)
    {
        if ((uint)targetEventIndex >= (uint)_events.Count || _judged[targetEventIndex])
        {
            return null;
        }

        var target = _events[targetEventIndex];
        double compensatedSec = onsetSongSeconds - (_options.InputLatencyOffsetMs / 1000.0);
        double timingErrMs = _options.WaitMode ? 0.0 : (compensatedSec - target.TimeSec) * 1000.0;

        if (!_options.WaitMode && Math.Abs(timingErrMs) > _options.OkWindowMs)
        {
            return null;
        }

        if (!verification.IsMatch)
        {
            if (_options.WaitMode)
            {
                return new JudgeEvent(targetEventIndex, HitGrade.WrongNote, timingErrMs, null, 0, _combo, Multiplier, techniqueFeedback);
            }

            return RecordResult(targetEventIndex, HitGrade.WrongNote, timingErrMs, null, techniqueFeedback);
        }

        HitGrade grade = _options.WaitMode ? HitGrade.Perfect : GradeTiming(Math.Abs(timingErrMs));
        return RecordResult(targetEventIndex, grade, timingErrMs, target.PrimaryMidi, techniqueFeedback);
    }

    /// <summary>
    /// Finds the nearest unjudged chart event within the OK window (or the next event in Wait Mode).
    /// </summary>
    public int FindCandidateIndex(double compensatedSongSeconds, bool includeChords = true)
    {
        AdvancePointer();

        if (_options.WaitMode)
        {
            if (_nextUnjudgedIndex >= _events.Count)
            {
                return -1;
            }

            var next = _events[_nextUnjudgedIndex];
            if (compensatedSongSeconds < next.TimeSec - (_options.OkWindowMs / 1000.0)
                || (!includeChords && next.IsChord))
            {
                return -1;
            }

            return _nextUnjudgedIndex;
        }

        double maxWindowSec = _options.OkWindowMs / 1000.0;
        int bestIdx = -1;
        double bestAbsErr = double.MaxValue;

        for (int i = _nextUnjudgedIndex; i < _events.Count; i++)
        {
            if (_judged[i])
            {
                continue;
            }

            double delta = compensatedSongSeconds - _events[i].TimeSec;
            if (delta < -maxWindowSec)
            {
                break;
            }

            double absErr = Math.Abs(delta);
            if (absErr <= maxWindowSec && absErr < bestAbsErr)
            {
                if (!includeChords && _events[i].IsChord)
                {
                    continue;
                }

                bestAbsErr = absErr;
                bestIdx = i;
            }
        }

        return bestIdx;
    }

    /// <summary>
    /// Finalizes any remaining unjudged notes as Miss and computes complete session results.
    /// </summary>
    public SessionResult FinalizeSession(List<JudgeEvent>? remainingEmitted = null)
    {
        for (int i = 0; i < _events.Count; i++)
        {
            if (!_grades[i].HasValue)
            {
                var ev = RecordResult(i, HitGrade.Miss, _options.OkWindowMs, null, null);
                remainingEmitted?.Add(ev);
            }
        }

        return BuildResultSnapshot();
    }

    public SessionResult BuildResultSnapshot()
    {
        double accuracy = AccuracyPercent;
        int stars = accuracy switch
        {
            >= 96.0 => 5,
            >= 88.0 => 4,
            >= 75.0 => 3,
            >= 60.0 => 2,
            > 0.0 => 1,
            _ => 0
        };

        var measureGroups = new SortedDictionary<int, (int total, int hit, int perf, int good, int ok, int miss, int wrong)>();
        for (int i = 0; i < _events.Count; i++)
        {
            int m = _events[i].MeasureIndex;
            measureGroups.TryGetValue(m, out var acc);
            acc.total++;
            switch (_grades[i])
            {
                case HitGrade.Perfect: acc.hit++; acc.perf++; break;
                case HitGrade.Good: acc.hit++; acc.good++; break;
                case HitGrade.Ok: acc.hit++; acc.ok++; break;
                case HitGrade.WrongNote: acc.wrong++; break;
                case HitGrade.Miss: acc.miss++; break;
            }

            measureGroups[m] = acc;
        }

        var measures = measureGroups
            .Select(kvp => new MeasureStats(
                kvp.Key,
                kvp.Value.total,
                kvp.Value.hit,
                kvp.Value.perf,
                kvp.Value.good,
                kvp.Value.ok,
                kvp.Value.miss,
                kvp.Value.wrong))
            .ToList();

        var sections = new List<SectionStats>(_song.Sections.Count);
        foreach (var sec in _song.Sections)
        {
            int secTotal = 0;
            int secHit = 0;
            int secFailed = 0;
            for (int i = 0; i < _events.Count; i++)
            {
                double t = _events[i].TimeSec;
                if (t >= sec.StartSec - 0.001 && t < sec.EndSec + 0.001)
                {
                    secTotal++;
                    if (_grades[i] is HitGrade.Perfect or HitGrade.Good or HitGrade.Ok)
                    {
                        secHit++;
                    }
                    else if (_grades[i] is HitGrade.Miss or HitGrade.WrongNote)
                    {
                        secFailed++;
                    }
                }
            }

            double secAcc = AccuracyFromFailures(secTotal, secFailed);
            sections.Add(new SectionStats(sec.Name, sec.StartSec, sec.EndSec, secTotal, secHit, secAcc));
        }

        SectionStats? weakest = sections
            .Where(s => s.TotalNotes > 0)
            .OrderBy(s => s.AccuracyPercent)
            .FirstOrDefault();

        return new SessionResult(
            (int)Math.Round(accuracy * 100),
            _maxCombo,
            accuracy,
            stars,
            _perfectCount,
            _goodCount,
            _okCount,
            _missCount,
            _wrongCount,
            _extraOnsets,
            measures,
            sections,
            weakest);
    }

    public bool TryGetTuningMidi(Tuning tuning, ChartNote note, out int mappedMidi)
    {
        if (_song.Tuning.StringCount == tuning.StringCount
            && (uint)note.StringIndex < (uint)tuning.StringCount
            && note.Fret >= 0)
        {
            mappedMidi = tuning.GetMidi(note.StringIndex, note.Fret);
            return mappedMidi != note.Midi;
        }

        mappedMidi = note.Midi;
        return false;
    }

    public bool TryGetStandardTuningMidi(ChartNote note, out int standardMidi) =>
        TryGetTuningMidi(Tuning.EStandard, note, out standardMidi);

    public IReadOnlyList<Tuning> GetCandidateAlternateTunings()
    {
        if (!_options.ForgiveWrongTuning || _song.Tuning.StringCount != Tuning.EStandard.StringCount)
        {
            return [];
        }

        if (_detectedPlayerTuning is not null)
        {
            return ReferenceEquals(_detectedPlayerTuning, Tuning.EStandard)
                ? [Tuning.EStandard]
                : [_detectedPlayerTuning, Tuning.EStandard];
        }

        return AlternateTunings;
    }

    public void RecordMatchedTuning(Tuning tuning)
    {
        for (int i = 0; i < AlternateTunings.Length; i++)
        {
            if (ReferenceEquals(AlternateTunings[i], tuning))
            {
                _tuningVotes[i]++;
                if (_tuningVotes[i] >= 2)
                {
                    _detectedPlayerTuning = tuning;
                }

                break;
            }
        }
    }

    public bool IsEventPitchMatch(float detectedHz, ChartEvent target)
    {
        if (IsPitchMatch(detectedHz, target.PrimaryMidi))
        {
            return true;
        }

        if (!_options.ForgiveWrongTuning || target.Notes.Length == 0)
        {
            return false;
        }

        var primary = target.Notes[0];

        if (_detectedPlayerTuning is not null
            && TryGetTuningMidi(_detectedPlayerTuning, primary, out int lockedMidi)
            && IsPitchMatch(detectedHz, lockedMidi))
        {
            return true;
        }

        if (TryGetStandardTuningMidi(primary, out int standardMidi)
            && IsPitchMatch(detectedHz, standardMidi))
        {
            RecordMatchedTuning(Tuning.EStandard);
            return true;
        }

        if (_detectedPlayerTuning is null)
        {
            for (int i = 0; i < AlternateTunings.Length; i++)
            {
                var candidate = AlternateTunings[i];
                if (ReferenceEquals(candidate, Tuning.EStandard))
                {
                    continue;
                }

                if (TryGetTuningMidi(candidate, primary, out int altMidi)
                    && IsPitchMatch(detectedHz, altMidi))
                {
                    RecordMatchedTuning(candidate);
                    return true;
                }
            }
        }

        return false;
    }

    public bool IsPitchMatch(float detectedHz, int targetMidi)
    {
        double cents = Math.Abs(MusicTheory.CentsFromMidi(detectedHz, targetMidi));
        if (cents <= _options.PitchToleranceCents)
        {
            return true;
        }

        if (_options.ForgiveOctaveErrors)
        {
            double centsUp = Math.Abs(MusicTheory.CentsFromMidi(detectedHz, targetMidi + 12));
            double centsDown = Math.Abs(MusicTheory.CentsFromMidi(detectedHz, targetMidi - 12));
            if (centsUp <= _options.PitchToleranceCents || centsDown <= _options.PitchToleranceCents)
            {
                return true;
            }
        }

        return false;
    }

    private HitGrade GradeTiming(double absErrorMs)
    {
        if (absErrorMs <= _options.PerfectWindowMs)
        {
            return HitGrade.Perfect;
        }

        if (absErrorMs <= _options.GoodWindowMs)
        {
            return HitGrade.Good;
        }

        return HitGrade.Ok;
    }

    private JudgeEvent RecordResult(int index, HitGrade grade, double timingErrMs, int? detectedMidi, string? techniqueFeedback)
    {
        _judged[index] = true;
        if (grade is HitGrade.Perfect or HitGrade.Good or HitGrade.Ok)
        {
            _combo++;
            if (_combo > _maxCombo)
            {
                _maxCombo = _combo;
            }
        }
        else
        {
            _combo = 0;
        }

        int previousScore = Score;
        // Replaying a note after seeking refreshes feedback without scoring it twice.
        if (!_grades[index].HasValue)
        {
            _grades[index] = grade;
            switch (grade)
            {
                case HitGrade.Perfect: _perfectCount++; break;
                case HitGrade.Good: _goodCount++; break;
                case HitGrade.Ok: _okCount++; break;
                case HitGrade.Miss: _missCount++; break;
                case HitGrade.WrongNote: _wrongCount++; break;
            }
        }

        AdvancePointer();
        return new JudgeEvent(index, grade, timingErrMs, detectedMidi, Score - previousScore, _combo, Multiplier, techniqueFeedback);
    }

    private void AdvancePointer()
    {
        while (_nextUnjudgedIndex < _events.Count && _judged[_nextUnjudgedIndex])
        {
            _nextUnjudgedIndex++;
        }
    }
}
