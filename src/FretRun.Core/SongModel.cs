// SPDX-License-Identifier: GPL-3.0-or-later

namespace FretRun.Core;

public enum Technique
{
    None = 0,
    HammerOn,
    PullOff,
    SlideUp,
    SlideDown,
    Bend,
    Vibrato,
    PalmMute,
    Harmonic,
    DeadNote
}

/// <summary>
/// A single note within a chart event.
/// StringIndex uses the FretRun convention: 0 = lowest-pitched string (6th string E2), 5 = highest (1st string E4).
/// </summary>
public sealed record ChartNote(
    double TimeSec,
    double DurationSec,
    int StringIndex,
    int Fret,
    int Midi,
    Technique[] Techniques,
    float BendSemitones = 0f)
{
    public bool IsDeadNote => HasTechnique(Technique.DeadNote);

    public bool HasTechnique(Technique technique)
    {
        for (int i = 0; i < Techniques.Length; i++)
        {
            if (Techniques[i] == technique)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// A playable rhythmic event (single note or chord) at a point in time.
/// </summary>
public sealed record ChartEvent(
    int Index,
    double TimeSec,
    double DurationSec,
    ChartNote[] Notes,
    string? ChordName,
    int MeasureIndex,
    int BeatIndex,
    int MinDifficulty = 1)
{
    public bool IsChord => Notes.Length > 1;
    public int PrimaryMidi => Notes.Length > 0 ? Notes[0].Midi : 0;
    public bool IsDeadNoteEvent
    {
        get
        {
            if (Notes.Length == 0)
            {
                return false;
            }

            for (int i = 0; i < Notes.Length; i++)
            {
                if (!Notes[i].IsDeadNote)
                {
                    return false;
                }
            }

            return true;
        }
    }

    public bool HasTechnique(Technique technique)
    {
        for (int i = 0; i < Notes.Length; i++)
        {
            if (Notes[i].HasTechnique(technique))
            {
                return true;
            }
        }

        return false;
    }
}

public sealed record Section(
    string Name,
    double StartSec,
    double EndSec,
    int StartMeasure,
    int EndMeasure);

public sealed record TempoPoint(
    double TimeSec,
    double Bpm,
    int Numerator,
    int Denominator,
    int Tick = 0);

/// <summary>
/// Normalized internal representation of a playable guitar song/track.
/// </summary>
public sealed class Song
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public required string Title { get; init; }
    public string Artist { get; init; } = "Unknown Artist";
    public string TrackName { get; init; } = "Guitar";
    public required Tuning Tuning { get; init; }
    public required IReadOnlyList<TempoPoint> TempoMap { get; init; }
    public required IReadOnlyList<ChartEvent> Events { get; init; }
    public required IReadOnlyList<Section> Sections { get; init; }
    public double DurationSec { get; init; }
    public int DifficultyLevels { get; init; } = 5;
    public string SourceFormat { get; init; } = "alphaTex";
    public string? SourcePath { get; init; }
    public byte[]? BackingMidiBytes { get; init; }
    public IReadOnlyList<BackingMidiTrack> BackingMidiTracks { get; init; } = [];
    public int? MidiProgram { get; init; }
    public string RecommendedPresetId { get; init; } = TonePresetLibrary.CleanSparkle.Id;
}

public sealed record BackingMidiTrack(int Index, bool IsMain, byte[] MidiBytes);
