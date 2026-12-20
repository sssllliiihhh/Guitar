// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;
using FretRun.Import;
using FretRun.TestKit;
using Xunit;

namespace FretRun.Import.Tests;

public sealed class ImportTests
{
    [Fact]
    public void GuitarPro_RepairsLegacyCyrillicTrackNamesWithoutChangingAccentedLatin()
    {
        var binary = TabImporter.ExportAlphaTexToGp7Bytes("""
            \title "Спокойная ночь"
            \artist "Кино"
            .
            \track "Þðèé Êàñïàðÿí"
            :4 0.6
            \track "Âèêòîð Öîé"
            :4 0.5
            \track "Êëàâèøè"
            :4 0.4
            \track "Èãîðü Òèõîìèðîâ"
            :4 0.3
            \track "Björk – À bientôt – ÆØÅ"
            :4 0.2
            \track "Ударные"
            :4 0.1
            """);
        string path = Path.Combine(Path.GetTempPath(), $"FretRun_TrackNames_{Guid.NewGuid():N}.gp");
        try
        {
            File.WriteAllBytes(path, binary);
            var info = TabImporter.InspectFile(path);
            Assert.Equal("Спокойная ночь", info.Title);
            Assert.Equal("Кино", info.Artist);
            Assert.Equal(
                ["Юрий Каспарян", "Виктор Цой", "Клавиши", "Игорь Тихомиров", "Björk – À bientôt – ÆØÅ", "Ударные"],
                info.Tracks.Select(track => track.Name));
            Assert.Equal("Виктор Цой", TabImporter.LoadFromBytes(binary, trackIndex: 1, generateBackingMidi: false).TrackName);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void DemoBacking_OnlyOmitsNotesFromTheSelectedGuitar()
    {
        const string score = """
            \title "Duet"
            .
            \track "Guitar"
            :4 0.6 0.5 0.4 0.3
            \track "Second"
            :4 0.2 0.1 0.2 0.1
            """;
        var first = TabImporter.LoadFromAlphaTex(score, 0, omitSelectedFromBacking: true);
        var second = TabImporter.LoadFromAlphaTex(score, 1, omitSelectedFromBacking: true);
        // AlphaTab emits the first note of each instrument on channels 0 and 2.
        byte[] lowE = [0x90, 40], highB = [0x92, 59], tempo = [0xff, 0x51];
        Assert.True(first.BackingMidiBytes.AsSpan().IndexOf(lowE) < 0);
        Assert.True(first.BackingMidiBytes.AsSpan().IndexOf(highB) >= 0);
        Assert.True(second.BackingMidiBytes.AsSpan().IndexOf(lowE) >= 0);
        Assert.True(second.BackingMidiBytes.AsSpan().IndexOf(highB) < 0);
        Assert.True(first.BackingMidiBytes.AsSpan().IndexOf(tempo) >= 0);

        var firstBacking = Assert.Single(first.BackingMidiTracks);
        Assert.Equal(1, firstBacking.Index);
        Assert.False(firstBacking.IsMain);
        Assert.True(firstBacking.MidiBytes.AsSpan().IndexOf(highB) >= 0);
        Assert.True(firstBacking.MidiBytes.AsSpan().IndexOf(lowE) < 0);
        Assert.True(firstBacking.MidiBytes.AsSpan().IndexOf(tempo) >= 0);

        var live = TabImporter.LoadFromAlphaTex(score, 0);
        Assert.Collection(live.BackingMidiTracks,
            main =>
            {
                Assert.Equal(0, main.Index);
                Assert.True(main.IsMain);
                Assert.True(main.MidiBytes.AsSpan().IndexOf(lowE) >= 0);
                Assert.True(main.MidiBytes.AsSpan().IndexOf(highB) < 0);
            },
            side => Assert.Equal(firstBacking.MidiBytes, side.MidiBytes));
    }

    [Fact]
    public void AlphaTex_OpenStrings_VerifiesStringIndexingAndMidiMapping()
    {
        var song = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.OpenStringsWarmup, generateBackingMidi: true);

        Assert.Equal("Open Strings Warmup", song.Title);
        Assert.Equal("FretRun Exercises", song.Artist);
        Assert.Equal(6, song.Tuning.StringCount);
        Assert.Equal(40, song.Tuning.OpenStringMidi[0]); // 6th string E2
        Assert.Equal(64, song.Tuning.OpenStringMidi[5]); // 1st string E4
        Assert.NotNull(song.BackingMidiBytes);
        Assert.True(song.BackingMidiBytes!.Length > 32);

        // First 6 notes: 0.6 (E2=40), 0.5 (A2=45), 0.4 (D3=50), 0.3 (G3=55), 0.2 (B3=59), 0.1 (E4=64).
        int[] expectedMidi = [40, 45, 50, 55, 59, 64];
        int[] expectedStringIdx = [0, 1, 2, 3, 4, 5];

        Assert.True(song.Events.Count >= 6);
        for (int i = 0; i < 6; i++)
        {
            var note = song.Events[i].Notes[0];
            Assert.Equal(expectedStringIdx[i], note.StringIndex);
            Assert.Equal(0, note.Fret);
            Assert.Equal(expectedMidi[i], note.Midi);
            Assert.Equal(song.Tuning.GetMidi(note.StringIndex, note.Fret), note.Midi);
        }
    }

    [Fact]
    public void AlphaTex_DropDTuning_ParsesCustomTuningAndPowerChords()
    {
        var song = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.PowerChordsRiff);

        Assert.Equal(38, song.Tuning.OpenStringMidi[0]); // Low D2
        Assert.Equal(45, song.Tuning.OpenStringMidi[1]); // A2
        Assert.True(song.Events[0].IsChord);
        Assert.Equal([38, 45], song.Events[0].Notes.Select(n => n.Midi).ToArray());
    }

    [Fact]
    public void AlphaTex_Capo2_ShiftsMidiPitchUpTwoSemitones()
    {
        var song = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.CapoStudy);

        Assert.Equal(2, song.Tuning.Capo);
        Assert.Equal(42, song.Events[0].Notes[0].Midi); // Open 6th string + Capo 2 = F#2 (42)
        Assert.Equal(song.Tuning.GetMidi(song.Events[0].Notes[0].StringIndex, song.Events[0].Notes[0].Fret), song.Events[0].Notes[0].Midi);
    }

    [Fact]
    public void AlphaTex_TempoAndTimeSignatureChange_ComputesExactNoteTimes()
    {
        var song = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.TempoChangeEtude);

        Assert.True(song.TempoMap.Count >= 2);
        // Bar 1: 4 quarters at 100 BPM -> 0.6 s per quarter -> bar 2 starts at 2.4 s.
        Assert.Equal(0.0, song.Events[0].TimeSec, 2);
        Assert.Equal(0.6, song.Events[1].TimeSec, 2);
        Assert.Equal(2.4, song.Events[4].TimeSec, 2);
        // Bar 2: 140 BPM -> 60/140 = 0.4286 s per quarter.
        Assert.Equal(2.4 + 60.0 / 140.0, song.Events[5].TimeSec, 2);
    }

    [Fact]
    public void AlphaTex_TechniquesShowcase_ExtractsBendVibratoSlideHammerOn()
    {
        var song = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.TechniquesShowcase);

        Assert.Contains(song.Events, e => e.HasTechnique(Technique.Bend));
        Assert.Contains(song.Events, e => e.HasTechnique(Technique.Vibrato));
        Assert.Contains(song.Events, e => e.HasTechnique(Technique.SlideUp) || e.HasTechnique(Technique.SlideDown));
        Assert.Contains(song.Events, e => e.HasTechnique(Technique.HammerOn));
    }

    [Fact]
    public void Gp7Roundtrip_ExportAndReimport_PreservesNotesAndTuning()
    {
        var original = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.OdeToJoy, generateBackingMidi: false);
        byte[] gp7Bytes = TabImporter.ExportAlphaTexToGp7Bytes(AlphaTexFixtures.OdeToJoy);

        Assert.True(gp7Bytes.Length > 100);

        var reloaded = TabImporter.LoadFromBytes(gp7Bytes, "gp", generateBackingMidi: false);
        Assert.Equal(original.Title, reloaded.Title);
        Assert.Equal(original.Events.Count, reloaded.Events.Count);
        for (int i = 0; i < original.Events.Count; i++)
        {
            Assert.Equal(original.Events[i].PrimaryMidi, reloaded.Events[i].PrimaryMidi);
            Assert.Equal(original.Events[i].TimeSec, reloaded.Events[i].TimeSec, 2);
        }
    }

    [Fact]
    public void BuiltinChartsDirectory_AllChartsParseCleanly()
    {
        string chartsDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "charts"));
        Assert.True(Directory.Exists(chartsDir), $"Charts directory not found: {chartsDir}");

        var files = Directory.GetFiles(chartsDir, "*.alphatex");
        Assert.True(files.Length >= 5);

        foreach (var file in files)
        {
            var song = TabImporter.LoadFromFile(file, generateBackingMidi: true);
            Assert.NotEmpty(song.Events);
            Assert.NotEmpty(song.Sections);
            Assert.NotNull(song.BackingMidiBytes);
            Assert.False(string.IsNullOrWhiteSpace(song.RecommendedPresetId));

            // Verify DifficultyGenerator produces valid charts across all 5 levels.
            for (int lvl = 1; lvl <= 5; lvl++)
            {
                var lvlEvents = DifficultyGenerator.GenerateLevel(song, lvl);
                Assert.NotEmpty(lvlEvents);
            }
        }
    }

    [Fact]
    public void TonePresetMatching_AssignsAuthenticPresetsPerSong()
    {
        var dropD = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.PowerChordsRiff, generateBackingMidi: false);
        var campfire = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.BasicChordsProgression, generateBackingMidi: false);
        var blues = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.TechniquesShowcase, generateBackingMidi: false);
        var clean = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.OpenStringsWarmup, generateBackingMidi: false);

        Assert.Equal(TonePresetLibrary.ModernMetal.Id, dropD.RecommendedPresetId);
        Assert.Equal(TonePresetLibrary.AcousticWarmth.Id, campfire.RecommendedPresetId);
        Assert.Equal(TonePresetLibrary.BluesCrunch.Id, blues.RecommendedPresetId);
        Assert.Equal(TonePresetLibrary.CleanSparkle.Id, clean.RecommendedPresetId);
    }

    [Fact]
    public void AlphaTex_And_Gp7_DeadNotes_ParseCorrectly()
    {
        const string tex = """
            \title "Dead Note Test"
            \tempo 120
            .
            0.6.4 x.6.4 (x.6 x.5 x.4).4 (5.5 x.4 7.3).4 |
            """;

        var song = TabImporter.LoadFromAlphaTex(tex, generateBackingMidi: false);
        Assert.Equal(4, song.Events.Count);

        Assert.False(song.Events[0].IsDeadNoteEvent);

        // Single dead note x.6
        Assert.True(song.Events[1].IsDeadNoteEvent);
        Assert.True(song.Events[1].Notes[0].IsDeadNote);

        // Multi-string dead strum (x.6 x.5 x.4) -> no bogus chord name
        Assert.True(song.Events[2].IsDeadNoteEvent);
        Assert.Equal(3, song.Events[2].Notes.Length);
        Assert.Null(song.Events[2].ChordName);

        // Mixed octave chord (5.5 x.4 7.3) -> middle string dead, outer strings pitched
        Assert.False(song.Events[3].IsDeadNoteEvent);
        Assert.Equal(3, song.Events[3].Notes.Length);
        Assert.Equal(1, song.Events[3].Notes.Count(n => n.IsDeadNote));

        // Roundtrip through Guitar Pro 7 (.gp)
        byte[] gp7 = TabImporter.ExportAlphaTexToGp7Bytes(tex);
        var fromGp = TabImporter.LoadFromBytes(gp7, "gp", generateBackingMidi: false);
        Assert.Equal(4, fromGp.Events.Count);
        Assert.True(fromGp.Events[1].IsDeadNoteEvent);
        Assert.True(fromGp.Events[2].IsDeadNoteEvent);
        Assert.False(fromGp.Events[3].IsDeadNoteEvent);
    }
}
