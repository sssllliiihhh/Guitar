// SPDX-License-Identifier: GPL-3.0-or-later

using AlphaTab;
using AlphaTab.Core.EcmaScript;
using AlphaTab.Exporter;
using AlphaTab.Importer;
using AlphaTab.Midi;
using AlphaTab.Model;
using FretRun.Core;
using Section = FretRun.Core.Section;
using Tuning = FretRun.Core.Tuning;

namespace FretRun.Import;

public sealed record TrackSummary(
    int Index,
    string Name,
    bool IsPercussion,
    bool IsStringed,
    int StringCount,
    int Capo);

public sealed record ImportedScoreInfo(
    string Title,
    string Artist,
    string SourceFormat,
    IReadOnlyList<TrackSummary> Tracks);

/// <summary>
/// Imports Guitar Pro (.gp/.gpx/.gp5/.gp4/.gp3), MusicXML, and alphaTex files via AlphaTab
/// and normalizes a selected guitar track into FretRun's internal Song model + backing MIDI.
/// </summary>
public static class TabImporter
{
    private static readonly string[] SupportedExtensions =
        [".gp", ".gpx", ".gp5", ".gp4", ".gp3", ".xml", ".musicxml", ".alphatex", ".tex"];

    public static bool IsSupportedFile(string path) =>
        SupportedExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    public static ImportedScoreInfo InspectFile(string path)
    {
        var score = LoadAlphaTabScoreFromFile(path, out string format);
        return BuildScoreInfo(score, format);
    }

    public static Song LoadFromFile(string path, int? trackIndex = null, bool generateBackingMidi = true,
        bool omitSelectedFromBacking = false)
    {
        var score = LoadAlphaTabScoreFromFile(path, out string format);
        return ConvertScoreToSong(score, trackIndex, format, path, generateBackingMidi, omitSelectedFromBacking);
    }

    public static Song LoadFromAlphaTex(string alphaTex, int? trackIndex = null, bool generateBackingMidi = true,
        bool omitSelectedFromBacking = false)
    {
        var settings = new Settings();
        var score = ScoreLoader.LoadAlphaTex(alphaTex, settings);
        return ConvertScoreToSong(score, trackIndex, "alphaTex", null, generateBackingMidi, omitSelectedFromBacking);
    }

    public static Song LoadFromBytes(byte[] bytes, string sourceFormat = "gp", int? trackIndex = null,
        bool generateBackingMidi = true, bool omitSelectedFromBacking = false)
    {
        var score = LoadBinaryScore(bytes, new Settings());
        return ConvertScoreToSong(score, trackIndex, sourceFormat, null, generateBackingMidi, omitSelectedFromBacking);
    }

    /// <summary>
    /// Exports an alphaTex string to Guitar Pro 7 (.gp) bytes using AlphaTab's Gp7Exporter.
    /// Useful for roundtrip testing and chart export.
    /// </summary>
    public static byte[] ExportAlphaTexToGp7Bytes(string alphaTex)
    {
        var settings = new Settings();
        var score = ScoreLoader.LoadAlphaTex(alphaTex, settings);
        var exporter = new Gp7Exporter();
        var u8 = exporter.Export(score, settings);
        return ToByteArray(u8);
    }

    private static Score LoadAlphaTabScoreFromFile(string path, out string format)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Tab file not found.", path);
        }

        string ext = Path.GetExtension(path).ToLowerInvariant();
        var settings = new Settings();

        if (ext is ".alphatex" or ".tex")
        {
            format = "alphaTex";
            string tex = File.ReadAllText(path);
            return ScoreLoader.LoadAlphaTex(tex, settings);
        }

        format = ext.TrimStart('.');
        byte[] data = File.ReadAllBytes(path);
        return LoadBinaryScore(data, settings);
    }

    private static Score LoadBinaryScore(byte[] bytes, Settings settings)
    {
        var score = ScoreLoader.LoadScoreFromBytes(new Uint8Array(bytes), settings);
        LegacyTabText.RestoreCyrillic(score);
        return score;
    }

    private static ImportedScoreInfo BuildScoreInfo(Score score, string format)
    {
        var tracks = new List<TrackSummary>();
        for (int i = 0; i < score.Tracks.Count; i++)
        {
            var t = score.Tracks[i];
            var staff = t.Staves.Count > 0 ? t.Staves[0] : null;
            tracks.Add(new TrackSummary(
                i,
                string.IsNullOrWhiteSpace(t.Name) ? $"Track {i + 1}" : t.Name,
                t.IsPercussion,
                staff?.IsStringed ?? false,
                staff?.Tuning.Count ?? 0,
                (int)(staff?.Capo ?? 0)));
        }

        return new ImportedScoreInfo(
            string.IsNullOrWhiteSpace(score.Title) ? "Untitled" : score.Title,
            string.IsNullOrWhiteSpace(score.Artist) ? "Unknown Artist" : score.Artist,
            format,
            tracks);
    }

    private static Song ConvertScoreToSong(
        Score score,
        int? requestedTrackIndex,
        string sourceFormat,
        string? sourcePath,
        bool generateBackingMidi,
        bool omitSelectedFromBacking)
    {
        if (score.Tracks.Count == 0)
        {
            throw new InvalidDataException("Score contains no tracks.");
        }

        Track track = SelectGuitarTrack(score, requestedTrackIndex);
        Staff staff = track.Staves.FirstOrDefault(s => s.IsStringed) ?? track.Staves[0];

        // Extract tuning.
        // AlphaTab Staff.Tuning is ordered highest-pitch string first (e.g., [64, 59, 55, 50, 45, 40]).
        // FretRun Tuning convention is index 0 = lowest-pitched string ([40, 45, 50, 55, 59, 64]).
        int[] openMidi;
        if (staff.Tuning.Count > 0)
        {
            var raw = staff.Tuning.Select(v => (int)v).ToArray();
            // Ensure lowest-first ordering (index 0 = lowest string).
            if (raw.Length >= 2 && raw[0] > raw[^1])
            {
                Array.Reverse(raw);
            }

            openMidi = raw;
        }
        else
        {
            openMidi = Tuning.EStandard.OpenStringMidi;
        }

        int capo = (int)staff.Capo;
        string tuningName = string.IsNullOrWhiteSpace(staff.TuningName) ? "Custom" : staff.TuningName;
        var tuning = new Tuning(openMidi, capo, tuningName);

        // Build TempoMap from MasterBars.
        var tempoChanges = new List<(int Tick, double Bpm, int Numerator, int Denominator)>();
        double currentBpm = score.Tempo > 0 ? score.Tempo : 120.0;
        tempoChanges.Add((0, currentBpm,
            score.MasterBars.Count > 0 ? (int)score.MasterBars[0].TimeSignatureNumerator : 4,
            score.MasterBars.Count > 0 ? (int)score.MasterBars[0].TimeSignatureDenominator : 4));

        foreach (var mb in score.MasterBars)
        {
            int barStartTick = (int)mb.Start;
            int num = mb.TimeSignatureNumerator > 0 ? (int)mb.TimeSignatureNumerator : 4;
            int den = mb.TimeSignatureDenominator > 0 ? (int)mb.TimeSignatureDenominator : 4;

            if (mb.TempoAutomations.Count > 0)
            {
                foreach (var ta in mb.TempoAutomations)
                {
                    int tick = barStartTick + (int)Math.Round(mb.CalculateDuration() * ta.RatioPosition);
                    if (ta.Value > 0)
                    {
                        currentBpm = ta.Value;
                        tempoChanges.Add((tick, currentBpm, num, den));
                    }
                }
            }
            else if (mb.Index > 0)
            {
                var prev = score.MasterBars[(int)mb.Index - 1];
                if (prev.TimeSignatureNumerator != mb.TimeSignatureNumerator
                    || prev.TimeSignatureDenominator != mb.TimeSignatureDenominator)
                {
                    tempoChanges.Add((barStartTick, currentBpm, num, den));
                }
            }
        }

        var tempoCalc = new TempoMapCalculator(tempoChanges);

        // Extract sections from MasterBars.
        var sections = BuildSections(score, tempoCalc);

        // Extract playable ChartEvents from Voice 0 across all bars of the selected staff.
        var rawEvents = new List<ChartEvent>();
        int eventIndex = 0;

        for (int barIdx = 0; barIdx < staff.Bars.Count; barIdx++)
        {
            var bar = staff.Bars[barIdx];
            if (bar.Voices.Count == 0)
            {
                continue;
            }

            var masterBar = bar.MasterBar;
            int barStartTick = (int)masterBar.Start;
            double ticksPerBeat = TempoMapCalculator.DefaultPpq * (4.0 / Math.Max(1, masterBar.TimeSignatureDenominator));

            var voice = bar.Voices[0];
            foreach (var beat in voice.Beats)
            {
                if (beat.IsRest || beat.IsEmpty || beat.Notes.Count == 0)
                {
                    continue;
                }

                int beatStartTick = (int)beat.AbsolutePlaybackStart;
                int beatDurTicks = (int)beat.PlaybackDuration;
                double timeSec = tempoCalc.TickToSeconds(beatStartTick);
                double durSec = tempoCalc.DurationTicksToSeconds(beatStartTick, beatDurTicks);
                int beatInMeasure = ticksPerBeat > 0 ? (int)Math.Floor((beatStartTick - barStartTick) / ticksPerBeat) : 0;

                var notesList = new List<ChartNote>(beat.Notes.Count);
                foreach (var n in beat.Notes)
                {
                    // Skip tied continuations (they extend previous note, not a new attack).
                    if (n.IsTieDestination)
                    {
                        continue;
                    }

                    // AlphaTab Note.String: 1 = lowest string (e.g., 6th string E2), N = highest string (1st string E4).
                    // Therefore 0-based lowest-first StringIndex = Clamp(n.String - 1, 0, stringCount - 1).
                    int stringIdx = Math.Clamp((int)n.String - 1, 0, tuning.StringCount - 1);
                    int fret = Math.Max(0, (int)n.Fret);

                    // Use AlphaTab's authoritative RealValue when valid, cross-checked with tuning.
                    int midi = n.RealValue > 0 ? (int)n.RealValue : tuning.GetMidi(stringIdx, fret);
                    var (techs, bendSemitones) = ExtractTechniques(n, beat);

                    notesList.Add(new ChartNote(
                        timeSec,
                        durSec,
                        stringIdx,
                        fret,
                        midi,
                        techs,
                        bendSemitones));
                }

                if (notesList.Count == 0)
                {
                    continue;
                }

                notesList.Sort((a, b) => a.StringIndex.CompareTo(b.StringIndex));
                string? chordName = beat.HasChord && beat.Chord is not null ? beat.Chord.Name : InferSimpleChordName(notesList);

                rawEvents.Add(new ChartEvent(
                    eventIndex++,
                    timeSec,
                    durSec,
                    notesList.ToArray(),
                    chordName,
                    barIdx,
                    Math.Max(0, beatInMeasure)));
            }
        }

        // Compute total duration.
        double durationSec = 0.0;
        if (score.MasterBars.Count > 0)
        {
            var lastMb = score.MasterBars[^1];
            durationSec = tempoCalc.TickToSeconds((int)(lastMb.Start + lastMb.CalculateDuration()));
        }

        if (rawEvents.Count > 0)
        {
            durationSec = Math.Max(durationSec, rawEvents[^1].TimeSec + rawEvents[^1].DurationSec + 0.5);
        }

        // Generate backing MIDI via AlphaTab MidiFileGenerator (for MeltySynth playback).
        var (midiBytes, midiTracks) = generateBackingMidi
            ? TryGenerateBackingMidi(score, (int)track.Index, omitSelectedFromBacking)
            : (null, []);

        int? midiProgram = track.PlaybackInfo is not null ? (int)track.PlaybackInfo.Program : null;

        var provisionalSong = new Song
        {
            Title = string.IsNullOrWhiteSpace(score.Title)
                ? (sourcePath is not null ? Path.GetFileNameWithoutExtension(sourcePath) : "Untitled")
                : score.Title,
            Artist = string.IsNullOrWhiteSpace(score.Artist) ? "Unknown Artist" : score.Artist,
            TrackName = string.IsNullOrWhiteSpace(track.Name) ? $"Track {track.Index + 1}" : track.Name,
            Tuning = tuning,
            TempoMap = tempoCalc.ToTempoPoints(),
            Events = rawEvents,
            Sections = sections,
            DurationSec = durationSec,
            DifficultyLevels = DifficultyGenerator.MaxLevel,
            SourceFormat = sourceFormat,
            SourcePath = sourcePath,
            BackingMidiBytes = midiBytes,
            BackingMidiTracks = midiTracks,
            MidiProgram = midiProgram
        };

        var matchedPreset = TonePresetLibrary.MatchForSong(provisionalSong, midiProgram);
        return new Song
        {
            Id = provisionalSong.Id,
            Title = provisionalSong.Title,
            Artist = provisionalSong.Artist,
            TrackName = provisionalSong.TrackName,
            Tuning = provisionalSong.Tuning,
            TempoMap = provisionalSong.TempoMap,
            Events = provisionalSong.Events,
            Sections = provisionalSong.Sections,
            DurationSec = provisionalSong.DurationSec,
            DifficultyLevels = provisionalSong.DifficultyLevels,
            SourceFormat = provisionalSong.SourceFormat,
            SourcePath = provisionalSong.SourcePath,
            BackingMidiBytes = provisionalSong.BackingMidiBytes,
            BackingMidiTracks = provisionalSong.BackingMidiTracks,
            MidiProgram = midiProgram,
            RecommendedPresetId = matchedPreset.Id
        };
    }

    private static Track SelectGuitarTrack(Score score, int? requestedIndex)
    {
        if (requestedIndex.HasValue && requestedIndex.Value >= 0 && requestedIndex.Value < score.Tracks.Count)
        {
            return score.Tracks[requestedIndex.Value];
        }

        // Prefer first non-percussion 6-stringed (or any stringed) track.
        var guitar6 = score.Tracks.FirstOrDefault(t =>
            !t.IsPercussion && t.Staves.Any(s => s.IsStringed && s.Tuning.Count == 6));
        if (guitar6 is not null)
        {
            return guitar6;
        }

        var anyStringed = score.Tracks.FirstOrDefault(t => !t.IsPercussion && t.Staves.Any(s => s.IsStringed));
        return anyStringed ?? score.Tracks[0];
    }

    private static List<Section> BuildSections(Score score, TempoMapCalculator tempoCalc)
    {
        var sections = new List<Section>();
        if (score.MasterBars.Count == 0)
        {
            return sections;
        }

        var markers = new List<(int BarIndex, string Name)>();
        for (int i = 0; i < score.MasterBars.Count; i++)
        {
            var mb = score.MasterBars[i];
            if (mb.IsSectionStart && mb.Section is not null)
            {
                string label = !string.IsNullOrWhiteSpace(mb.Section.Text)
                    ? mb.Section.Text
                    : (!string.IsNullOrWhiteSpace(mb.Section.Marker) ? mb.Section.Marker : $"Section {markers.Count + 1}");
                markers.Add((i, label));
            }
        }

        if (markers.Count == 0)
        {
            // Auto-chunk into 4-bar sections so Riff Repeater and section breakdown always work.
            int step = Math.Max(4, score.MasterBars.Count / 4);
            for (int start = 0; start < score.MasterBars.Count; start += step)
            {
                int end = Math.Min(score.MasterBars.Count - 1, start + step - 1);
                double startSec = tempoCalc.TickToSeconds((int)score.MasterBars[start].Start);
                var endBar = score.MasterBars[end];
                double endSec = tempoCalc.TickToSeconds((int)(endBar.Start + endBar.CalculateDuration()));
                sections.Add(new Section($"Bars {start + 1}–{end + 1}", startSec, endSec, start, end));
            }

            return sections;
        }

        if (markers[0].BarIndex > 0)
        {
            markers.Insert(0, (0, "Intro"));
        }

        for (int m = 0; m < markers.Count; m++)
        {
            int startBar = markers[m].BarIndex;
            int endBar = m + 1 < markers.Count ? markers[m + 1].BarIndex - 1 : score.MasterBars.Count - 1;
            double startSec = tempoCalc.TickToSeconds((int)score.MasterBars[startBar].Start);
            var lastMb = score.MasterBars[endBar];
            double endSec = tempoCalc.TickToSeconds((int)(lastMb.Start + lastMb.CalculateDuration()));
            sections.Add(new Section(markers[m].Name, startSec, endSec, startBar, endBar));
        }

        return sections;
    }

    private static (Technique[] Techniques, float BendSemitones) ExtractTechniques(Note note, Beat beat)
    {
        var list = new List<Technique>();
        float bendSemitones = 0f;

        if (note.HasBend)
        {
            list.Add(Technique.Bend);
            // AlphaTab bend value is in quarter-tones (4 = full step = 2 semitones).
            if (note.MaxBendPoint is not null && note.MaxBendPoint.Value > 0)
            {
                bendSemitones = (float)(note.MaxBendPoint.Value / 2.0);
            }
            else
            {
                bendSemitones = 2f;
            }
        }

        if (note.Vibrato != VibratoType.None || beat.Vibrato != VibratoType.None)
        {
            list.Add(Technique.Vibrato);
        }

        if (note.IsHammerPullOrigin || note.IsHammerPullDestination)
        {
            if (note.HammerPullOrigin is not null)
            {
                list.Add(note.Fret >= note.HammerPullOrigin.Fret ? Technique.HammerOn : Technique.PullOff);
            }
            else if (note.HammerPullDestination is not null)
            {
                list.Add(note.HammerPullDestination.Fret >= note.Fret ? Technique.HammerOn : Technique.PullOff);
            }
            else
            {
                list.Add(Technique.HammerOn);
            }
        }

        if (note.SlideOutType != SlideOutType.None)
        {
            if (note.SlideOutType is SlideOutType.OutUp or SlideOutType.PickSlideUp)
            {
                list.Add(Technique.SlideUp);
            }
            else if (note.SlideOutType is SlideOutType.OutDown or SlideOutType.PickSlideDown)
            {
                list.Add(Technique.SlideDown);
            }
            else if (note.SlideTarget is not null)
            {
                list.Add(note.SlideTarget.Fret >= note.Fret ? Technique.SlideUp : Technique.SlideDown);
            }
            else
            {
                list.Add(Technique.SlideUp);
            }
        }
        else if (note.SlideInType == SlideInType.IntoFromBelow)
        {
            list.Add(Technique.SlideUp);
        }
        else if (note.SlideInType == SlideInType.IntoFromAbove)
        {
            list.Add(Technique.SlideDown);
        }

        if (note.IsPalmMute || beat.IsPalmMute)
        {
            list.Add(Technique.PalmMute);
        }

        if (note.IsHarmonic)
        {
            list.Add(Technique.Harmonic);
        }

        if (note.IsDead)
        {
            list.Add(Technique.DeadNote);
        }

        return (list.Distinct().ToArray(), bendSemitones);
    }

    private static string? InferSimpleChordName(List<ChartNote> notes)
    {
        var pitched = notes.Where(n => !n.IsDeadNote).ToList();
        if (pitched.Count < 2)
        {
            return null;
        }

        int rootMidi = pitched.Min(n => n.Midi);
        int rootPc = ((rootMidi % 12) + 12) % 12;
        var intervals = pitched.Select(n => (((n.Midi - rootMidi) % 12) + 12) % 12).Distinct().OrderBy(x => x).ToArray();
        string rootName = MusicTheory.MidiToPitchClass(rootPc);

        if (intervals.SequenceEqual([0, 7]))
        {
            return rootName + "5";
        }

        if (intervals.Contains(4) && intervals.Contains(7))
        {
            return intervals.Contains(10) ? rootName + "7" : rootName;
        }

        if (intervals.Contains(3) && intervals.Contains(7))
        {
            return intervals.Contains(10) ? rootName + "m7" : rootName + "m";
        }

        return null;
    }

    private static (byte[]? Mix, IReadOnlyList<BackingMidiTrack> Tracks) TryGenerateBackingMidi(
        Score score, int mainTrack, bool omitMain)
    {
        try
        {
            var settings = new Settings();
            var midiFile = new MidiFile();
            var handler = new AlphaSynthMidiFileHandler(midiFile, smf1Mode: true);
            var generator = new MidiFileGenerator(score, settings, handler);
            generator.Generate();
            // AlphaTab can merge several instruments into one MIDI track. Use
            // score track IDs, keeping global timing events in every isolate.
            var tracks = new List<BackingMidiTrack>();
            foreach (var track in score.Tracks)
            {
                int index = (int)track.Index;
                bool isMain = index == mainTrack;
                if (isMain && omitMain) continue;

                var isolated = new MidiFile
                {
                    Format = midiFile.Format,
                    Division = midiFile.Division,
                    TickShift = midiFile.TickShift
                };
                bool hasNotes = false;
                foreach (var part in midiFile.Tracks)
                {
                    var target = new MidiTrack();
                    foreach (var midiEvent in part.Events)
                    {
                        if (midiEvent.Track != index && midiEvent.Type is not (
                            MidiEventType.TempoChange or MidiEventType.TimeSignature or MidiEventType.EndOfTrack))
                            continue;

                        target.AddEvent(midiEvent);
                        hasNotes |= midiEvent.Type == MidiEventType.NoteOn;
                    }
                    if (target.Events.Count > 0) isolated.Tracks.Add(target);
                }

                if (hasNotes)
                    tracks.Add(new BackingMidiTrack(index, isMain, ToByteArray(isolated.ToBinary())));
            }

            if (omitMain)
            {
                foreach (var part in midiFile.Tracks)
                {
                    var events = part.Events;
                    for (int i = events.Count - 1; i >= 0; i--)
                    {
                        if (events[i].Track == mainTrack && events[i].Type is MidiEventType.NoteOn or MidiEventType.NoteOff)
                            events.RemoveAt(i);
                    }
                }
            }
            return (ToByteArray(midiFile.ToBinary()), tracks);
        }
        catch
        {
            return (null, []);
        }
    }

    private static byte[] ToByteArray(Uint8Array u8)
    {
        int len = (int)u8.Length;
        byte[] result = new byte[len];
        for (int i = 0; i < len; i++)
        {
            result[i] = (byte)u8[i];
        }

        return result;
    }
}
