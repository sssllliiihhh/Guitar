// SPDX-License-Identifier: GPL-3.0-or-later

namespace FretRun.Core;

public enum HitGrade
{
    Perfect,
    Good,
    Ok,
    Miss,
    WrongNote
}

public enum DifficultyPreset
{
    Beginner,
    Normal,
    Hardcore
}

public sealed record JudgeOptions(
    double PerfectWindowMs = 35.0,
    double GoodWindowMs = 70.0,
    double OkWindowMs = 110.0,
    double PitchToleranceCents = 50.0,
    bool ForgiveOctaveErrors = false,
    bool WaitMode = false,
    double InputLatencyOffsetMs = 0.0,
    bool EnableTechniques = true,
    bool ForgiveWrongTuning = false,
    Tuning? PlayerTuning = null)
{
    public static JudgeOptions FromPreset(DifficultyPreset preset) => preset switch
    {
        DifficultyPreset.Beginner => new JudgeOptions(50.0, 95.0, 145.0, 75.0, ForgiveOctaveErrors: true, ForgiveWrongTuning: true),
        DifficultyPreset.Hardcore => new JudgeOptions(22.0, 45.0, 75.0, 35.0, ForgiveOctaveErrors: false, ForgiveWrongTuning: false),
        _ => new JudgeOptions(PitchToleranceCents: 65.0, ForgiveOctaveErrors: true, ForgiveWrongTuning: true)
    };
}

public readonly record struct JudgeEvent(
    int EventIndex,
    HitGrade Grade,
    double TimingErrorMs,
    int? DetectedMidi,
    int ScoreAwarded,
    int Combo,
    int Multiplier,
    string? TechniqueFeedback = null);

public sealed record MeasureStats(
    int MeasureIndex,
    int TotalNotes,
    int HitNotes,
    int PerfectCount,
    int GoodCount,
    int OkCount,
    int MissCount,
    int WrongCount)
{
    public double AccuracyPercent => Judge.AccuracyFromFailures(TotalNotes, MissCount + WrongCount);
}

public sealed record SectionStats(
    string SectionName,
    double StartSec,
    double EndSec,
    int TotalNotes,
    int HitNotes,
    double AccuracyPercent);

public sealed record SessionResult(
    int TotalScore,
    int MaxCombo,
    double AccuracyPercent,
    int Stars,
    int PerfectCount,
    int GoodCount,
    int OkCount,
    int MissCount,
    int WrongNoteCount,
    int ExtraOnsets,
    IReadOnlyList<MeasureStats> Measures,
    IReadOnlyList<SectionStats> Sections,
    SectionStats? WeakestSection);
