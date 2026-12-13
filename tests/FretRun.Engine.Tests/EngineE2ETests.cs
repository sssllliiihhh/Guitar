// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Audio;
using FretRun.Core;
using FretRun.Engine;
using FretRun.Import;
using FretRun.Synth;
using FretRun.TestKit;
using Xunit;

namespace FretRun.Engine.Tests;

public sealed class EngineE2ETests
{
    private const int SampleRate = 48000;

    [Fact]
    public void E2E_SingleNoteSong_WithJitterAndNoise_ScoresAtLeast95PercentPerfectOrGood()
    {
        var song = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.OdeToJoy, generateBackingMidi: false);
        var perf = SyntheticGuitar.RenderSong(song, new GuitarRenderOptions(
            SampleRate: SampleRate,
            MaxTimingJitterMs: 18.0,
            MaxDetuneCents: 10f,
            NoiseSnrDb: 36f,
            Seed: 101));

        using var backend = new FileBackend(perf.Samples, SampleRate, realTimePacing: false);
        var sessionCfg = new SessionConfig(
            new AudioConfig(AudioBackendType.File, SampleRate: SampleRate),
            new JudgeOptions(),
            MetronomeEnabled: false,
            BackingEnabled: false);

        using var session = new GameSession(song, sessionCfg, backend);
        var result = session.RunOfflineToCompletion(backend);

        double perfGoodPct = ((result.PerfectCount + result.GoodCount) * 100.0) / song.Events.Count;
        Assert.True(perfGoodPct >= 95.0,
            $"Expected >= 95% Perfect+Good, got {perfGoodPct:F1}% (P={result.PerfectCount}, G={result.GoodCount}, Ok={result.OkCount}, M={result.MissCount}, W={result.WrongNoteCount})");
    }

    [Fact]
    public void E2E_SingleNoteSong_WithInjectedErrors_JudgeCatchesAtLeast90PercentOfErrors()
    {
        var song = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.OdeToJoy, generateBackingMidi: false);
        var perf = SyntheticGuitar.RenderSong(song, new GuitarRenderOptions(
            SampleRate: SampleRate,
            MaxTimingJitterMs: 10.0,
            MissProbability: 0.08,
            WrongNoteProbability: 0.08,
            LateErrorProbability: 0.06,
            Seed: 202));

        int injectedErrors = perf.GroundTruth.Count(g => g.IsMissed || g.IsWrongNote || g.IsLateError);
        Assert.True(injectedErrors >= 3, $"Test fixture should inject at least 3 errors, got {injectedErrors}");

        using var backend = new FileBackend(perf.Samples, SampleRate, realTimePacing: false);
        var sessionCfg = new SessionConfig(
            new AudioConfig(AudioBackendType.File, SampleRate: SampleRate),
            new JudgeOptions(),
            MetronomeEnabled: false,
            BackingEnabled: false);

        using var session = new GameSession(song, sessionCfg, backend);
        var result = session.RunOfflineToCompletion(backend);

        int detectedErrors = result.MissCount + result.WrongNoteCount;
        double catchRate = (detectedErrors * 100.0) / injectedErrors;
        Assert.True(catchRate >= 90.0,
            $"Expected Judge to catch >= 90% of {injectedErrors} injected errors, caught {detectedErrors} ({catchRate:F1}%).");
    }

    [Fact]
    public void E2E_ChordsSong_CampfireProgression_HighAccuracy()
    {
        var song = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.BasicChordsProgression, generateBackingMidi: false);
        var perf = SyntheticGuitar.RenderSong(song, new GuitarRenderOptions(
            SampleRate: SampleRate,
            StrumStaggerMs: 8.0,
            MaxTimingJitterMs: 12.0,
            NoiseSnrDb: 38f,
            Seed: 303));

        using var backend = new FileBackend(perf.Samples, SampleRate, realTimePacing: false);
        var sessionCfg = new SessionConfig(
            new AudioConfig(AudioBackendType.File, SampleRate: SampleRate),
            new JudgeOptions(),
            MetronomeEnabled: false,
            BackingEnabled: false);

        using var session = new GameSession(song, sessionCfg, backend);
        var result = session.RunOfflineToCompletion(backend);

        Assert.True(result.AccuracyPercent >= 90.0,
            $"Expected >= 90% chord accuracy, got {result.AccuracyPercent:F1}% (P={result.PerfectCount}, G={result.GoodCount}, M={result.MissCount}, W={result.WrongNoteCount})");
    }

    [Fact]
    public void E2E_DropDPowerChords_Overdrive_HighAccuracy()
    {
        var song = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.PowerChordsRiff, generateBackingMidi: false);
        var perf = SyntheticGuitar.RenderSong(song, new GuitarRenderOptions(
            SampleRate: SampleRate,
            DistortionDrive: 2.5f,
            StrumStaggerMs: 6.0,
            MaxTimingJitterMs: 12.0,
            Seed: 404));

        using var backend = new FileBackend(perf.Samples, SampleRate, realTimePacing: false);
        var sessionCfg = new SessionConfig(
            new AudioConfig(AudioBackendType.File, SampleRate: SampleRate),
            new JudgeOptions(),
            MetronomeEnabled: false,
            BackingEnabled: false);

        using var session = new GameSession(song, sessionCfg, backend);
        var result = session.RunOfflineToCompletion(backend);

        Assert.True(result.AccuracyPercent >= 90.0,
            $"Expected >= 90% Drop D power chord accuracy with overdrive, got {result.AccuracyPercent:F1}% (P={result.PerfectCount}, G={result.GoodCount}, Ok={result.OkCount}, M={result.MissCount}, W={result.WrongNoteCount})");
    }

    [Fact]
    public void E2E_RiffRepeater_LoopsAndStepsUpSpeed()
    {
        var song = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.OpenStringsWarmup, generateBackingMidi: false);
        // Render 2 clean loops of the first 2.4 seconds at 0.80 speed (duration = 3.0s per loop).
        var loopSong = new Song
        {
            Title = song.Title,
            Tuning = song.Tuning,
            TempoMap = song.TempoMap,
            Events = song.Events.Where(e => e.TimeSec < 2.2).Select((e, i) => e with { Index = i, TimeSec = e.TimeSec / 0.80 }).ToList(),
            Sections = song.Sections,
            DurationSec = 4.0
        };

        var perf = SyntheticGuitar.RenderSong(loopSong, new GuitarRenderOptions(SampleRate: SampleRate, Seed: 505));
        using var backend = new FileBackend(perf.Samples, SampleRate, realTimePacing: false);

        var rr = new RiffRepeaterConfig(
            Enabled: true,
            LoopStartSec: 0.0,
            LoopEndSec: 2.3,
            InitialSpeed: 0.80,
            SpeedStep: 0.05,
            MaxSpeed: 1.0,
            AccuracyToAdvancePct: 75.0);

        var cfg = new SessionConfig(
            new AudioConfig(AudioBackendType.File, SampleRate: SampleRate),
            new JudgeOptions(),
            MetronomeEnabled: false,
            BackingEnabled: false,
            RiffRepeater: rr);

        using var session = new GameSession(song, cfg, backend);
        session.RunOfflineToCompletion(backend);

        Assert.True(session.RepeaterLoopsCompleted >= 1, $"Expected >= 1 repeater loop, got {session.RepeaterLoopsCompleted}");
        Assert.True(session.CurrentSpeed > 0.80, $"Expected speed to step up above 0.80, got {session.CurrentSpeed:F2}");
    }

    [Fact]
    public void SongPreviewPlayer_RendersLiveAmpAudio_SupportsSeekAndLivePresetSwitch()
    {
        var song = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.PowerChordsRiff, generateBackingMidi: false);
        using var player = new SongPreviewPlayer(SampleRate, enableSpeakerOutput: false);
        player.LoadSong(song, TonePresetLibrary.ModernMetal, enableBacking: false);

        Assert.True(player.DurationSec > 2.0);
        // Simulate playback by calling RenderStereoBlock directly (headless, no hardware speaker needed).
        player.Seek(0.2);
        Assert.InRange(player.PositionSec, 0.19, 0.21);

        // Start playback flag via Play() (safe even without speaker output; then render blocks).
        player.Play();
        float[] block = new float[2048 * 2];
        double energyMetal = 0.0;
        for (int b = 0; b < 6; b++)
        {
            player.RenderStereoBlock(block);
            for (int i = 0; i < block.Length; i++)
            {
                energyMetal += block[i] * block[i];
            }
        }

        Assert.True(energyMetal > 0.1, "Expected non-zero audio energy from SongPreviewPlayer.");

        // Live preset switch mid-playback should not crash and continues producing finite audio.
        player.SetPreset(TonePresetLibrary.GrungeCleanChorus);
        player.RenderStereoBlock(block);
        Assert.All(block, s => Assert.False(float.IsNaN(s) || float.IsInfinity(s)));

        player.Stop();
        Assert.False(player.IsPlaying);
    }

    [Theory]
    [InlineData("OdeToJoy")]
    [InlineData("BasicChords")]
    [InlineData("PowerChords")]
    [InlineData("OpenStrings")]
    [InlineData("BluesScale")]
    public void E2E_DemoGuitarSynth_HitsNotesAndChordsWithHighAccuracy(string fixture)
    {
        string tex = fixture switch
        {
            "OdeToJoy" => AlphaTexFixtures.OdeToJoy,
            "BasicChords" => AlphaTexFixtures.BasicChordsProgression,
            "OpenStrings" => AlphaTexFixtures.OpenStringsWarmup,
            "BluesScale" => AlphaTexFixtures.PentatonicRun,
            _ => AlphaTexFixtures.PowerChordsRiff
        };

        var song = TabImporter.LoadFromAlphaTex(tex, generateBackingMidi: false);
        float[] demoBuf = DemoGuitarSynth.RenderDemoPerformance(song, SampleRate, speed: 1.0);

        using var backend = new FileBackend(demoBuf, SampleRate, realTimePacing: false);
        var sessionCfg = new SessionConfig(
            new AudioConfig(AudioBackendType.File, SampleRate: SampleRate),
            new JudgeOptions(),
            MetronomeEnabled: false,
            BackingEnabled: false);

        using var session = new GameSession(song, sessionCfg, backend);
        var result = session.RunOfflineToCompletion(backend);

        Assert.True(result.AccuracyPercent >= 95.0,
            $"DemoGuitarSynth ({fixture}) expected >= 95% accuracy, got {result.AccuracyPercent:F1}% (P={result.PerfectCount}, G={result.GoodCount}, Ok={result.OkCount}, M={result.MissCount}, W={result.WrongNoteCount})");
    }
}
