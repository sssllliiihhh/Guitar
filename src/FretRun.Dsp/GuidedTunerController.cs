// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;

namespace FretRun.Dsp;

public enum StringTuneState
{
    Pending,
    Active,
    InTune,
    Skipped
}

public sealed record GuidedStringStatus(
    int StringIndex,
    int DisplayStringNumber,
    int TargetMidi,
    string TargetNoteName,
    double TargetHz,
    StringTuneState State);

public sealed record GuidedTunerSnapshot(
    int ActiveStringIndex,
    int ActiveDisplayStringNumber,
    string TargetNoteName,
    double TargetHz,
    float DetectedHz,
    string DetectedNoteName,
    double CentsFromTarget,
    double LockProgress,
    string DirectionHint,
    string GuidanceText,
    bool HasSignal,
    bool AllStringsTuned,
    IReadOnlyList<GuidedStringStatus> Strings);

/// <summary>
/// Rocksmith-style guided string-by-string tuning controller.
/// Always measures deviation relative to the ACTIVE string's target pitch for the chosen song tuning
/// (so e.g. when tuning from E Standard to Drop D, it tells the player to tune the 6th string DOWN from E2 to D2).
/// Automatically locks each string and advances once held within ±4.5 cents for 0.45 s.
/// </summary>
public sealed class GuidedTunerController
{
    private readonly Tuning _tuning;
    private readonly StringTuneState[] _states;
    private readonly double _inTuneToleranceCents;
    private readonly double _holdSecondsToLock;

    private int _activeIndex;
    private double _holdAccumSec;

    public GuidedTunerController(
        Tuning targetTuning,
        double inTuneToleranceCents = 4.5,
        double holdSecondsToLock = 0.45)
    {
        _tuning = targetTuning ?? throw new ArgumentNullException(nameof(targetTuning));
        _inTuneToleranceCents = Math.Max(1.0, inTuneToleranceCents);
        _holdSecondsToLock = Math.Max(0.05, holdSecondsToLock);
        _states = new StringTuneState[_tuning.StringCount];
        Reset();
    }

    public Tuning TargetTuning => _tuning;
    public int ActiveStringIndex => _activeIndex;

    public int ActiveTargetMidi =>
        _tuning.GetMidi(Math.Clamp(_activeIndex, 0, _tuning.StringCount - 1), 0);

    public double ActiveTargetHz => MusicTheory.MidiToHz(ActiveTargetMidi);

    public bool AllStringsTuned
    {
        get
        {
            for (int i = 0; i < _states.Length; i++)
            {
                if (_states[i] is not (StringTuneState.InTune or StringTuneState.Skipped))
                {
                    return false;
                }
            }

            return true;
        }
    }

    public void Reset()
    {
        for (int i = 0; i < _states.Length; i++)
        {
            _states[i] = i == 0 ? StringTuneState.Active : StringTuneState.Pending;
        }

        _activeIndex = 0;
        _holdAccumSec = 0.0;
    }

    public void SelectString(int stringIndex)
    {
        if ((uint)stringIndex >= (uint)_states.Length)
        {
            return;
        }

        if (_states[_activeIndex] == StringTuneState.Active)
        {
            _states[_activeIndex] = StringTuneState.Pending;
        }

        _activeIndex = stringIndex;
        _states[_activeIndex] = StringTuneState.Active;
        _holdAccumSec = 0.0;
    }

    public void SkipCurrentString()
    {
        if ((uint)_activeIndex < (uint)_states.Length)
        {
            _states[_activeIndex] = StringTuneState.Skipped;
            AdvanceToNextUntuned();
        }
    }

    /// <summary>
    /// Feeds a live chromatic tuner reading + elapsed delta time since last update.
    /// Returns a complete UI-ready snapshot including exact guidance toward the song's required tuning.
    /// </summary>
    public GuidedTunerSnapshot Update(TunerReading reading, double deltaTimeSec)
    {
        if (AllStringsTuned)
        {
            return BuildSnapshot(reading, 0.0, 1.0, "✓", "Все струны настроены! Можно начинать игру.");
        }

        int targetMidi = ActiveTargetMidi;
        double targetHz = MusicTheory.MidiToHz(targetMidi);
        string targetName = MusicTheory.MidiToNoteName(targetMidi);
        int dispNum = _tuning.ToDisplayStringNumber(_activeIndex);

        if (!reading.HasSignal || reading.Hz <= 0f)
        {
            _holdAccumSec = Math.Max(0.0, _holdAccumSec - deltaTimeSec * 0.6);
            string prompt = _tuning.Capo > 0
                ? $"Дёрните {dispNum}-ю струну (с капо на {_tuning.Capo}-м ладу должна звучать {targetName})"
                : $"Дёрните {dispNum}-ю струну — настройте в {targetName} ({targetHz:F1} Гц)";
            return BuildSnapshot(reading, 0.0, _holdAccumSec / _holdSecondsToLock, "♪", prompt);
        }

        double centsFromTarget = MusicTheory.CentsDifference(reading.Hz, targetHz);
        double semitonesDiff = centsFromTarget / 100.0;

        string arrow;
        string guidance;

        if (Math.Abs(centsFromTarget) <= _inTuneToleranceCents)
        {
            _holdAccumSec += Math.Max(0.0, deltaTimeSec);
            arrow = "✓";
            guidance = $"ИДЕАЛЬНО ({targetName}, {centsFromTarget:+0.0;-0.0}c) — удерживайте...";

            if (_holdAccumSec >= _holdSecondsToLock)
            {
                _states[_activeIndex] = StringTuneState.InTune;
                AdvanceToNextUntuned();
                return BuildSnapshot(
                    reading,
                    centsFromTarget,
                    1.0,
                    "✓",
                    AllStringsTuned
                        ? "Все струны настроены! Можно начинать игру."
                        : $"Струна {dispNum} ({targetName}) настроена! Переходим к следующей...");
            }
        }
        else
        {
            _holdAccumSec = Math.Max(0.0, _holdAccumSec - deltaTimeSec * 1.5);

            if (centsFromTarget < -85.0)
            {
                arrow = "↑↑";
                guidance = $"Сейчас {reading.NoteName} — нужно {targetName}. Подтяните {dispNum}-ю струну вверх ({Math.Abs(semitonesDiff):F1} пт)";
            }
            else if (centsFromTarget < 0.0)
            {
                arrow = "↑";
                guidance = $"Ниже на {Math.Abs(centsFromTarget):F0} центов — слегка подтяните {dispNum}-ю струну ↑";
            }
            else if (centsFromTarget > 85.0)
            {
                arrow = "↓↓";
                guidance = $"Сейчас {reading.NoteName} — нужно {targetName}. Ослабьте {dispNum}-ю струну вниз ({semitonesDiff:F1} пт)";
            }
            else
            {
                arrow = "↓";
                guidance = $"Выше на {centsFromTarget:F0} центов — слегка ослабьте {dispNum}-ю струну ↓";
            }
        }

        return BuildSnapshot(reading, centsFromTarget, Math.Clamp(_holdAccumSec / _holdSecondsToLock, 0.0, 1.0), arrow, guidance);
    }

    private void AdvanceToNextUntuned()
    {
        _holdAccumSec = 0.0;
        for (int i = _activeIndex + 1; i < _states.Length; i++)
        {
            if (_states[i] == StringTuneState.Pending)
            {
                _activeIndex = i;
                _states[i] = StringTuneState.Active;
                return;
            }
        }

        for (int i = 0; i < _states.Length; i++)
        {
            if (_states[i] == StringTuneState.Pending)
            {
                _activeIndex = i;
                _states[i] = StringTuneState.Active;
                return;
            }
        }
    }

    private GuidedTunerSnapshot BuildSnapshot(
        TunerReading reading,
        double centsFromTarget,
        double lockProgress,
        string arrow,
        string guidance)
    {
        var list = new GuidedStringStatus[_states.Length];
        for (int i = 0; i < _states.Length; i++)
        {
            int midi = _tuning.GetMidi(i, 0);
            list[i] = new GuidedStringStatus(
                i,
                _tuning.ToDisplayStringNumber(i),
                midi,
                MusicTheory.MidiToNoteName(midi),
                MusicTheory.MidiToHz(midi),
                _states[i]);
        }

        int activeMidi = ActiveTargetMidi;
        return new GuidedTunerSnapshot(
            _activeIndex,
            _tuning.ToDisplayStringNumber(_activeIndex),
            MusicTheory.MidiToNoteName(activeMidi),
            MusicTheory.MidiToHz(activeMidi),
            reading.Hz,
            reading.HasSignal ? reading.NoteName : "--",
            centsFromTarget,
            lockProgress,
            arrow,
            guidance,
            reading.HasSignal,
            AllStringsTuned,
            list);
    }
}
