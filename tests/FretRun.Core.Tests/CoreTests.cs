// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;
using Xunit;

namespace FretRun.Core.Tests;

public sealed class CoreTests
{
    [Fact]
    public void Tuning_GetMidi_ComputesWithCapoAndConvention()
    {
        var std = Tuning.EStandard;
        Assert.Equal(40, std.GetMidi(0, 0)); // 6th string open E2
        Assert.Equal(45, std.GetMidi(0, 5)); // 6th string 5th fret A2 == 5th string open
        Assert.Equal(64, std.GetMidi(5, 0)); // 1st string open E4
        Assert.Equal(6, std.ToDisplayStringNumber(0));
        Assert.Equal(1, std.ToDisplayStringNumber(5));

        var capo2 = std with { Capo = 2 };
        Assert.Equal(42, capo2.GetMidi(0, 0)); // F#2
        Assert.Equal(47, capo2.GetMidi(0, 5)); // B2
    }

    [Fact]
    public void MusicTheory_ConversionsRoundTrip()
    {
        Assert.Equal(440.0, MusicTheory.MidiToHz(69), 6);
        Assert.Equal(82.406889, MusicTheory.MidiToHz(40), 4);
        Assert.Equal("E2", MusicTheory.MidiToNoteName(40));
        Assert.Equal("A4", MusicTheory.MidiToNoteName(69));
        Assert.Equal(40, MusicTheory.ParseNoteName("E2"));
        Assert.Equal(46, MusicTheory.ParseNoteName("Bb2"));
        Assert.Equal(46, MusicTheory.ParseNoteName("A#2"));
        Assert.Equal(0.0, MusicTheory.CentsFromMidi(440.0, 69), 4);
    }

    [Fact]
    public void TempoMapCalculator_HandlesTempoChange()
    {
        // Measure 1 (4 quarters = 3840 ticks) at 120 BPM = 2.0 sec.
        // Measure 2 (4 quarters = 3840 ticks) at 60 BPM = 4.0 sec.
        var calc = new TempoMapCalculator([(0, 120.0, 4, 4), (3840, 60.0, 4, 4)]);
        Assert.Equal(0.0, calc.TickToSeconds(0), 6);
        Assert.Equal(0.5, calc.TickToSeconds(960), 6);
        Assert.Equal(2.0, calc.TickToSeconds(3840), 6);
        Assert.Equal(3.0, calc.TickToSeconds(3840 + 960), 6);
        Assert.Equal(6.0, calc.TickToSeconds(7680), 6);
    }

    [Fact]
    public void Judge_ScoringComboMultiplierAndWaitMode()
    {
        var events = Enumerable.Range(0, 12)
            .Select(i => new ChartEvent(i, 1.0 + i * 0.5, 0.3, [new ChartNote(1.0 + i * 0.5, 0.3, 0, 0, 40, [])], null, i / 4, i % 4))
            .ToList();

        var song = new Song
        {
            Title = "Judge Test",
            Tuning = Tuning.EStandard,
            TempoMap = [new TempoPoint(0, 120, 4, 4)],
            Events = events,
            Sections = [new Section("Intro", 0, 8.0, 0, 2)],
            DurationSec = 8.0
        };

        var judge = new Judge(song, new JudgeOptions());
        Assert.Equal(100.0, judge.AccuracyPercent);
        for (int i = 0; i < 12; i++)
        {
            var res = judge.EvaluateMonophonicHit(1.0 + i * 0.5 + 0.01, (float)MusicTheory.MidiToHz(40), 0.95f);
            Assert.NotNull(res);
            Assert.Equal(HitGrade.Perfect, res.Value.Grade);
        }

        Assert.Equal(12, judge.Combo);
        Assert.Equal(2, judge.Multiplier); // 10+ combo -> x2
        var final = judge.FinalizeSession();
        Assert.Equal(100.0, final.AccuracyPercent, 2);
        Assert.Equal(5, final.Stars);
        Assert.Equal(10000, final.TotalScore);

        var evaluated = new Judge(song);
        Assert.Equal(HitGrade.Ok, evaluated.EvaluateMonophonicHit(1.09, (float)MusicTheory.MidiToHz(40), 1)?.Grade);
        Assert.Equal(100.0, evaluated.AccuracyPercent);
        var misses = new List<JudgeEvent>();
        evaluated.AdvanceTime(1.7, misses);
        Assert.Equal(HitGrade.Miss, Assert.Single(misses).Grade);
        Assert.Equal(11 * 100d / 12, evaluated.AccuracyPercent, 6);
        evaluated.SeekToTime(1.5);
        evaluated.AdvanceTime(1.7, misses);
        Assert.Equal(11 * 100d / 12, evaluated.AccuracyPercent, 6);
        Assert.Equal(HitGrade.WrongNote, evaluated.EvaluateMonophonicHit(2.0, (float)MusicTheory.MidiToHz(45), 1)?.Grade);
        Assert.Equal(10 * 100d / 12, evaluated.AccuracyPercent, 6);
        var earlyFinish = evaluated.FinalizeSession();
        Assert.Equal(100d / 12, earlyFinish.AccuracyPercent, 6);
        Assert.Equal(10, earlyFinish.MissCount);
        Assert.Equal(1, earlyFinish.WrongNoteCount);

        // Wait Mode test
        var waitJudge = new Judge(song, new JudgeOptions(WaitMode: true));
        Assert.False(waitJudge.ShouldWaitAt(0.5));
        Assert.True(waitJudge.ShouldWaitAt(1.0));
        // Wrong note in wait mode should NOT consume event 0
        var wrong = waitJudge.EvaluateMonophonicHit(1.0, (float)MusicTheory.MidiToHz(45), 0.95f);
        Assert.Equal(HitGrade.WrongNote, wrong?.Grade);
        Assert.True(waitJudge.ShouldWaitAt(1.0));
        // Right note unlocks Wait Mode
        var ok = waitJudge.EvaluateMonophonicHit(1.0, (float)MusicTheory.MidiToHz(40), 0.95f);
        Assert.Equal(HitGrade.Perfect, ok?.Grade);
        Assert.False(waitJudge.ShouldWaitAt(1.0));
    }

    [Fact]
    public void DifficultyGenerator_And_DynamicAdaptation()
    {
        var chord = new ChartNote[]
        {
            new(0.0, 0.5, 0, 0, 40, []),
            new(0.0, 0.5, 1, 2, 47, []),
            new(0.0, 0.5, 2, 2, 52, [Technique.Bend], 2f),
            new(0.0, 0.5, 3, 0, 55, [])
        };

        var events = new List<ChartEvent>
        {
            new(0, 0.0, 0.25, chord, "Em", 0, 0),
            new(1, 0.25, 0.25, chord, "Em", 0, 1),
            new(2, 0.50, 0.25, chord, "Em", 0, 2),
            new(3, 0.75, 0.25, chord, "Em", 0, 3)
        };

        var song = new Song
        {
            Title = "Diff Test",
            Tuning = Tuning.EStandard,
            TempoMap = [new TempoPoint(0, 120, 4, 4)],
            Events = events,
            Sections = [new Section("Verse", 0, 1.5, 0, 0)],
            DurationSec = 1.5
        };

        var lvl1 = DifficultyGenerator.GenerateLevel(song, 1);
        var lvl3 = DifficultyGenerator.GenerateLevel(song, 3);
        var lvl5 = DifficultyGenerator.GenerateLevel(song, 5);

        Assert.True(lvl1.Count <= lvl5.Count);
        Assert.All(lvl1, e => Assert.Single(e.Notes)); // Root note only
        Assert.All(lvl3, e => Assert.True(e.Notes.Length <= 2)); // Power chord reduction
        Assert.Equal(4, lvl5[0].Notes.Length);

        var tracker = new DynamicDifficultyTracker(song, initialLevel: 2);
        Assert.Equal(3, tracker.UpdateSectionPerformance("Verse", 95.0)); // Level up
        Assert.Equal(2, tracker.UpdateSectionPerformance("Verse", 50.0)); // Level down
    }

    [Fact]
    public void Judge_SeekToTime_JumpsForwardWithoutPenalizingAndResetsBackward()
    {
        var events = Enumerable.Range(0, 8)
            .Select(i => new ChartEvent(i, 1.0 + i * 1.0, 0.3, [new ChartNote(1.0 + i * 1.0, 0.3, 0, 0, 40, [])], null, i / 4, i % 4))
            .ToList();

        var song = new Song
        {
            Title = "Seek Test",
            Tuning = Tuning.EStandard,
            TempoMap = [new TempoPoint(0, 120, 4, 4)],
            Events = events,
            Sections =
            [
                new Section("Intro", 0.0, 4.0, 0, 0),
                new Section("Verse2", 4.0, 9.0, 1, 1)
            ],
            DurationSec = 9.0
        };

        var judge = new Judge(song, new JudgeOptions());

        // Jump forward to Verse2 (t = 4.0s -> events 0, 1, 2 at 1s, 2s, 3s are skipped without Miss penalty)
        judge.SeekToTime(4.0);
        var skippedMisses = new List<JudgeEvent>();
        judge.AdvanceTime(4.0, skippedMisses);
        Assert.Empty(skippedMisses);

        // Event 3 at t = 4.0s should be playable and hit Perfect
        var hit = judge.EvaluateMonophonicHit(4.0, (float)MusicTheory.MidiToHz(40), 0.95f);
        Assert.NotNull(hit);
        Assert.Equal(3, hit.Value.EventIndex);
        Assert.Equal(HitGrade.Perfect, hit.Value.Grade);

        // Jump backward to Intro (t = 1.0s) -> events from 1.0s onward become playable again
        judge.SeekToTime(1.0);
        var hitIntro = judge.EvaluateMonophonicHit(1.0, (float)MusicTheory.MidiToHz(40), 0.95f);
        Assert.NotNull(hitIntro);
        Assert.Equal(0, hitIntro.Value.EventIndex);
        Assert.Equal(HitGrade.Perfect, hitIntro.Value.Grade);
    }

    [Theory]
    [InlineData(DifficultyPreset.Beginner, true)]
    [InlineData(DifficultyPreset.Normal, true)]
    [InlineData(DifficultyPreset.Hardcore, false)]
    public void Judge_DropDChartPlayedInEStandard_FollowsDifficultyPreset(DifficultyPreset preset, bool shouldAcceptEStandard)
    {
        var song = new Song
        {
            Title = "Drop D Test",
            Tuning = Tuning.DropD,
            TempoMap = [new TempoPoint(0, 120, 4, 4)],
            Events =
            [
                // 6th string open in Drop D = D2 (MIDI 38); same fret on E Standard guitar = E2 (MIDI 40)
                new ChartEvent(0, 1.0, 0.4, [new ChartNote(1.0, 0.4, 0, 0, 38, [])], null, 0, 0),
                // 6th string fret 3 in Drop D = F2 (MIDI 41); same fret on E Standard guitar = G2 (MIDI 43)
                new ChartEvent(1, 2.0, 0.4, [new ChartNote(2.0, 0.4, 0, 3, 41, [])], null, 0, 1),
                // 6th string fret 0 wrong fret on E Standard (F2 = 41, neither D2=38 nor E2=40)
                new ChartEvent(2, 3.0, 0.4, [new ChartNote(3.0, 0.4, 0, 0, 38, [])], null, 0, 2)
            ],
            Sections = [new Section("Main", 0, 4.0, 0, 1)],
            DurationSec = 4.0
        };

        var judge = new Judge(song, JudgeOptions.FromPreset(preset));

        var ev0 = judge.EvaluateMonophonicHit(1.0, (float)MusicTheory.MidiToHz(40), 0.95f);
        var ev1 = judge.EvaluateMonophonicHit(2.0, (float)MusicTheory.MidiToHz(43), 0.95f);
        var ev2Wrong = judge.EvaluateMonophonicHit(3.0, (float)MusicTheory.MidiToHz(41), 0.95f);

        Assert.NotNull(ev0);
        Assert.NotNull(ev1);
        Assert.NotNull(ev2Wrong);
        Assert.Equal(shouldAcceptEStandard ? HitGrade.Perfect : HitGrade.WrongNote, ev0.Value.Grade);
        Assert.Equal(shouldAcceptEStandard ? HitGrade.Perfect : HitGrade.WrongNote, ev1.Value.Grade);
        Assert.Equal(HitGrade.WrongNote, ev2Wrong.Value.Grade);
    }

    [Fact]
    public void Judge_NormalMode_AdaptsToOtherGuitarTuningsAndOctaveHarmonics()
    {
        // E Standard chart played on a Drop D guitar (6th string is 2 semitones lower: D2=38 instead of E2=40).
        var eStdSong = new Song
        {
            Title = "E Standard Test",
            Tuning = Tuning.EStandard,
            TempoMap = [new TempoPoint(0, 120, 4, 4)],
            Events =
            [
                new ChartEvent(0, 1.0, 0.4, [new ChartNote(1.0, 0.4, 0, 0, 40, [])], null, 0, 0),
                new ChartEvent(1, 2.0, 0.4, [new ChartNote(2.0, 0.4, 0, 3, 43, [])], null, 0, 1),
                // 2nd harmonic (octave up) of Drop D open 6th string (D3 = 50)
                new ChartEvent(2, 3.0, 0.4, [new ChartNote(3.0, 0.4, 0, 0, 40, [])], null, 0, 2)
            ],
            Sections = [new Section("Main", 0, 4.0, 0, 1)],
            DurationSec = 4.0
        };

        var judge = new Judge(eStdSong, JudgeOptions.FromPreset(DifficultyPreset.Normal));
        Assert.Equal(HitGrade.Perfect, judge.EvaluateMonophonicHit(1.0, (float)MusicTheory.MidiToHz(38), 0.9f)?.Grade);
        Assert.Equal(HitGrade.Perfect, judge.EvaluateMonophonicHit(2.0, (float)MusicTheory.MidiToHz(41), 0.9f)?.Grade);
        Assert.Equal(HitGrade.Perfect, judge.EvaluateMonophonicHit(3.0, (float)MusicTheory.MidiToHz(50), 0.9f)?.Grade);
    }
}
