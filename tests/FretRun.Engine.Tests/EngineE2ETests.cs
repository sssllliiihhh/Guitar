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
    public void PreviewAndGame_BackgroundPlaysAtUsableVolumeWithoutACustomSoundFont()
    {
        var song = TabImporter.LoadFromAlphaTex("""
            \title "Duet"
            .
            \track "Lead"
            :1 0.6
            \track "Rhythm"
            :1 0.5
            """, omitSelectedFromBacking: true);
        using var player = new SongPreviewPlayer(SampleRate, enableSpeakerOutput: false);
        player.LoadSong(song, TonePresetLibrary.CleanSparkle);
        player.SetVolume(0);
        player.Play();

        var buffer = new float[8192];
        player.RenderStereoBlock(buffer);
        float backingRms = MathF.Sqrt(buffer.Average(sample => sample * sample));
        Assert.InRange(backingRms, 0.015f, 0.22f);

        player.SetBackingTrackMuted(1, true);
        player.RenderStereoBlock(buffer);
        Assert.Equal(0f, buffer.Max(Math.Abs));

        player.TogglePause();
        player.Seek(0.2);
        player.RenderStereoBlock(buffer);
        Assert.Equal(0f, buffer.Max(Math.Abs));
        Assert.Equal(0.2, player.PositionSec, 3);

        player.SetBackingTrackMuted(1, false);
        player.Play();
        player.RenderStereoBlock(buffer);
        Assert.True(buffer.Max(Math.Abs) > 0.001f);

        using var audio = new ManualOutput();
        using var session = new GameSession(song, new SessionConfig(
            new AudioConfig(AudioBackendType.File), new JudgeOptions(),
            MetronomeEnabled: false, GuitarMonitoringEnabled: false, SynthesizeGuitar: true), audio);
        session.Start();
        audio.PlayBlocks(8);
        Assert.InRange(audio.OutputRms, 0.015f, 0.22f);
        session.SetBackingTrackMuted(1, true);
        audio.PlayBlocks(1);
        Assert.Equal(0f, audio.OutputRms);
    }

    [Theory]
    [InlineData(36)]
    [InlineData(42)]
    [InlineData(49)]
    public void BackingPlayer_DefaultBankPlaysMidiPercussionWithoutSharpJumps(byte note)
    {
        byte[] midi =
        [
            0x4d, 0x54, 0x68, 0x64, 0, 0, 0, 6, 0, 0, 0, 1, 0x01, 0xe0,
            0x4d, 0x54, 0x72, 0x6b, 0, 0, 0, 13,
            0, 0x99, note, 100, 0x83, 0x60, 0x89, note, 0, 0, 0xff, 0x2f, 0
        ];
        var player = new BackingPlayer(SampleRate);
        player.LoadMidi(midi);
        var buffer = new float[8192];
        player.MixStereo(buffer, isPaused: false);
        Assert.True(buffer.Max(Math.Abs) > 0.001f);
        float maxJump = 0f;
        for (int i = 2; i < buffer.Length; i += 2)
            maxJump = Math.Max(maxJump, Math.Abs(buffer[i] - buffer[i - 2]));
        Assert.InRange(maxJump, 0f, 0.16f);
    }

    [Fact]
    public void DemoSpeaker_PullsContinuousAudioAndKeepsPositionDuringPause()
    {
        StereoRenderCallback? render = null;
        using var backend = FileBackend.CreateDemoOutput(SampleRate, (_, callback) =>
        {
            render = callback;
            return new ManualSpeaker();
        });
        var processor = new PositionProcessor();
        backend.Start(new AudioConfig(AudioBackendType.File), processor);
        Assert.NotNull(render);

        var first = new float[502];
        var second = new float[614];
        Assert.Equal(first.Length, render(first));
        Assert.Equal(1f, first[0]);
        Assert.Equal(251f, first[^1]);
        backend.IsPaused = true;
        render(first);
        Assert.All(first, sample => Assert.Equal(0f, sample));
        backend.IsPaused = false;
        Assert.Equal(second.Length, render(second));
        Assert.Equal(252f, second[0]);
        Assert.Equal(558f, second[^1]);
    }

    private sealed class PositionProcessor : IAudioProcessor
    {
        public void Process(ReadOnlySpan<float> input, Span<float> output, long samplePos)
        {
            for (int i = 0; i < input.Length; i++)
                output[i * 2] = output[i * 2 + 1] = samplePos + i + 1;
        }
    }

    private sealed class ManualSpeaker : IStereoAudioOutput
    {
        public int SampleRate => EngineE2ETests.SampleRate;
        public bool IsPlaying { get; private set; } = true;
        public void Play() => IsPlaying = true;
        public void Pause() => IsPlaying = false;
        public void Stop() => IsPlaying = false;
        public void Dispose() => Stop();
    }

    [Fact]
    public void Sampler_ChordStrumsMatchPreviewAcrossAudioBlocksWithoutAllocations()
    {
        var song = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.BasicChordsProgression, generateBackingMidi: false);
        var expected = DemoGuitarSynth.RenderDemoPerformance(song, 44100, .75);
        var actual = new float[expected.Length];
        var track = new DemoGuitarTrack(song.Events, 44100);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < actual.Length; i += 317)
            track.Render(actual.AsSpan(i, Math.Min(317, actual.Length - i)), i * .75 / 44100, .75);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        for (int i = 0; i < actual.Length; i++)
            Assert.InRange(Math.Abs(expected[i] - actual[i]), 0, .00001f);
    }

    [Fact]
    public void Sampler_AlternatesTakesAndDampsMutedStrings()
    {
        static ChartEvent Hit(int i, params Technique[] techniques) =>
            new(i, i * .5, .5, [new ChartNote(i * .5, .5, 0, 0, 40, techniques)], null, 0, 0);
        var track = new DemoGuitarTrack([Hit(1), Hit(2), Hit(3, Technique.PalmMute), Hit(4, Technique.DeadNote)], SampleRate);
        float[] pcm = new float[SampleRate * 2];
        track.Render(pcm, .5, 1);
        float Peak(int hit, int ms) => pcm.AsSpan(hit * SampleRate / 2 + ms * 48, 2400).ToArray().Max(Math.Abs);
        Assert.True(Peak(0, 250) > .02f && Peak(1, 250) > .02f);
        Assert.True(Peak(2, 0) > .02f && Peak(2, 250) < Peak(0, 250) * .2f);
        Assert.True(Peak(3, 0) > .02f && Peak(3, 100) < .005f);
        // Compare normalized shapes, so gain variation alone cannot satisfy the test.
        double cross = 0, a = 0, b = 0;
        for (int i = 0; i < 4800; i++)
        {
            float x = pcm[i], y = pcm[i + SampleRate / 2];
            cross += x * y;
            a += x * x;
            b += y * y;
        }
        Assert.True(Math.Abs(cross) < .95 * Math.Sqrt(a * b));
    }

    private sealed class ManualOutput(int deviceRate = SampleRate) : IAudioBackend
    {
        private IAudioProcessor? _processor;
        private readonly float[] _silent = new float[480];
        private float[] _output = new float[960];
        private long _position;
        public AudioBackendType BackendType => AudioBackendType.File;
        public int SampleRate { get; private set; } = EngineE2ETests.SampleRate;
        public double ReportedLatencyMs => 0;
        public bool IsRunning => _processor != null;
        public float OutputRms => MathF.Sqrt(_output.Average(sample => sample * sample));
        public float FirstLeft => _output[0];
        public float LastLeft => _output[^2];
        public IReadOnlyList<AudioDeviceInfo> ListDevices() => [];
        public void Start(AudioConfig config, IAudioProcessor processor)
        {
            SampleRate = deviceRate;
            _processor = processor;
        }
        public void Stop() => _processor = null;
        public void Dispose() => Stop();
        public void PlayBlock(ReadOnlySpan<float> input)
        {
            if (_output.Length != input.Length * 2)
                _output = new float[input.Length * 2];
            _processor!.Process(input, _output, _position);
            _position += input.Length;
        }
        public void PlayBlocks(int blocks)
        {
            for (int i = 0; i < blocks; i++)
                PlayBlock(_silent);
        }
    }

    [Theory]
    [InlineData(0.0015)]
    [InlineData(0.01)]
    [InlineData(0.40)]
    public void WaitMode_NoteAtDifferentInputLevelsResumesBackingSmoothly(double amplitude)
    {
        const int deviceRate = 44100;
        var song = TabImporter.LoadFromAlphaTex("""
            \title "Wait test"
            \tempo 112
            .
            \track "Lead"
            :4 r 0.6
            \track "Rhythm"
            :1 0.5
            """, omitSelectedFromBacking: true);
        using var audio = new ManualOutput(deviceRate);
        using var session = new GameSession(song, new SessionConfig(
            new AudioConfig(AudioBackendType.File), new JudgeOptions(WaitMode: true),
            MetronomeEnabled: false, GuitarMonitoringEnabled: false), audio);
        session.Start();
        Assert.Equal(deviceRate, session.Clock.SampleRate);

        Assert.True(SpinWait.SpinUntil(() =>
        {
            if (session.Clock.IsWaiting) return true;
            audio.PlayBlocks(1);
            Thread.Sleep(2);
            return session.Clock.IsWaiting;
        }, TimeSpan.FromSeconds(2)));
        Assert.True(Math.Abs(audio.LastLeft) > 0.0001f);
        double waitSec = session.Clock.Seconds;
        float beforeWait = audio.LastLeft;
        audio.PlayBlocks(1);
        Assert.Equal(beforeWait, audio.FirstLeft);
        audio.PlayBlocks(12);
        Assert.Equal(0f, audio.OutputRms);
        Assert.Equal(waitSec, session.Clock.Seconds);

        var note = Assert.Single(song.Events);
        var input = new float[480 * 12];
        double hz = MusicTheory.MidiToHz(note.PrimaryMidi);
        for (int i = 0; i < input.Length; i++)
            input[i] = (float)(amplitude * Math.Sin(2 * Math.PI * hz * i / deviceRate));
        audio.PlayBlock(input);

        Assert.True(SpinWait.SpinUntil(() => session.Events.TryPeek(out _) && !session.Clock.IsWaiting,
            TimeSpan.FromSeconds(2)));
        Assert.True(session.Events.TryRead(out var hit));
        Assert.Equal(HitGrade.Perfect, hit.Grade);
        audio.PlayBlocks(1);
        Assert.Equal(0f, audio.FirstLeft);
        Assert.True(audio.OutputRms > 0.001f);
        Assert.True(session.Clock.Seconds > waitSec);
    }

    [Theory]
    [InlineData(0.007)]
    [InlineData(0.40)]
    public void WaitMode_RingingStringNeedsAnotherAttackForRepeatedNotes(double amplitude)
    {
        var song = TabImporter.LoadFromAlphaTex(". :8 0.6 0.6 0.6 0.6", generateBackingMidi: false);
        using var audio = new ManualOutput();
        using var session = new GameSession(song, new SessionConfig(
            new AudioConfig(AudioBackendType.File), new JudgeOptions(WaitMode: true),
            MetronomeEnabled: false, BackingEnabled: false, GuitarMonitoringEnabled: false), audio);
        session.Start();
        Assert.True(SpinWait.SpinUntil(() =>
        {
            audio.PlayBlocks(1);
            Thread.Sleep(2);
            return session.Clock.IsWaiting;
        }, TimeSpan.FromSeconds(2)));

        double hz = MusicTheory.MidiToHz(song.Events[0].PrimaryMidi);
        var note = new float[480];
        for (int block = 0; block < 90; block++)
        {
            for (int i = 0; i < note.Length; i++)
            {
                double t = (block * note.Length + i) / (double)SampleRate;
                // A sustained note with changing level, without another pluck.
                double envelope = 0.75 + 0.25 * Math.Cos(2 * Math.PI * 5 * t);
                note[i] = (float)(amplitude * envelope * Math.Sin(2 * Math.PI * hz * t));
            }
            audio.PlayBlock(note);
            Thread.Sleep(2);
        }

        Assert.True(session.Clock.IsWaiting);
        Assert.True(session.Events.TryRead(out var first));
        Assert.Equal(0, first.EventIndex);
        Assert.Equal(HitGrade.Perfect, first.Grade);
        Assert.False(session.Events.TryRead(out _));

        audio.PlayBlocks(8);
        var newPluck = new float[480 * 12];
        SyntheticGuitar.MixPluckedNote(newPluck, 0, newPluck.Length, hz, SampleRate, amplitude: (float)amplitude);
        audio.PlayBlock(newPluck);
        Assert.True(SpinWait.SpinUntil(() => session.Events.TryPeek(out _), TimeSpan.FromSeconds(2)));
        Assert.True(session.Events.TryRead(out var second));
        Assert.Equal(1, second.EventIndex);
        Assert.Equal(HitGrade.Perfect, second.Grade);
    }

    [Fact]
    public void E2E_NoteNearEndOfTimingWindowCanFinishPitchConfirmation()
    {
        var song = TabImporter.LoadFromAlphaTex(". :4 r 0.6", generateBackingMidi: false);
        var note = Assert.Single(song.Events);
        var samples = new float[SampleRate * 2];
        int attack = (int)((note.TimeSec + 0.100) * SampleRate);
        SyntheticGuitar.MixPluckedNote(samples, attack, SampleRate / 4, MusicTheory.MidiToHz(note.PrimaryMidi), SampleRate);

        using var backend = new FileBackend(samples, SampleRate, realTimePacing: false);
        using var session = new GameSession(song, new SessionConfig(
            new AudioConfig(AudioBackendType.File), new JudgeOptions(),
            MetronomeEnabled: false, BackingEnabled: false), backend);
        var result = session.RunOfflineToCompletion(backend);
        Assert.Equal(1, result.OkCount);
    }

    [Fact]
    public void Demo_PlaysAndCreditsTheFullChartWithoutDetectingMicrophoneInput()
    {
        var song = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.BasicChordsProgression, generateBackingMidi: false);
        const double speed = 0.6;
        var silence = new float[(int)((song.DurationSec / speed + 1) * SampleRate)];
        using var audio = new FileBackend(silence, SampleRate);
        using var session = new GameSession(song, new SessionConfig(
            new AudioConfig(AudioBackendType.File), JudgeOptions.FromPreset(DifficultyPreset.Hardcore),
            Speed: speed, DifficultyLevel: 1, DynamicDifficulty: true,
            MetronomeEnabled: false, SynthesizeGuitar: true), audio);

        Assert.Equal(song.Events.Count, session.ActiveEvents.Count);
        Assert.Contains(session.ActiveEvents, note => note.IsChord);
        var result = session.RunOfflineToCompletion(audio);
        Assert.Equal(100.0, result.AccuracyPercent);
        Assert.Equal(song.Events.Count, result.PerfectCount);
        Assert.Equal(0, result.MissCount);
        Assert.Equal(0, result.WrongNoteCount);
        for (int i = 0; i < song.Events.Count; i++)
        {
            Assert.True(session.Events.TryRead(out var hit));
            Assert.Equal(HitGrade.Perfect, hit.Grade);
            Assert.Equal(i, hit.EventIndex);
            Assert.Equal(0, hit.TimingErrorMs);
        }
        Assert.False(session.Events.TryRead(out _));
    }

    [Fact]
    public void Demo_ChangingSpeedAndSeeking_SchedulesAttacksOnTheHighwayClock()
    {
        var song = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.OpenStringsWarmup, generateBackingMidi: false);
        var secondNote = song.Events[1];
        using var audio = new ManualOutput();
        using var session = new GameSession(song, new SessionConfig(
            new AudioConfig(AudioBackendType.File), new JudgeOptions(),
            BackingEnabled: false, MetronomeEnabled: false, SynthesizeGuitar: true), audio);
        session.Start();
        session.SeekToSeconds(secondNote.TimeSec - .20);
        audio.PlayBlocks(10);
        session.SetSpeed(.5);
        audio.PlayBlocks(20);
        Assert.Equal(secondNote.TimeSec, session.Clock.Seconds, 7);
        Assert.True(session.InputPeakLevel < .001f);
        audio.PlayBlocks(1);
        Assert.True(session.InputPeakLevel > .01f);

        session.SetPaused(true);
        audio.PlayBlocks(10);
        Assert.Equal(secondNote.TimeSec + .005, session.Clock.Seconds, 7);
        session.SetPaused(false);
        session.SeekToSeconds(secondNote.TimeSec - .20);
        audio.PlayBlocks(10);
        session.SetSpeed(.75);
        audio.PlayBlocks(20);
        Assert.Equal(secondNote.TimeSec, session.Clock.Seconds, 7);
        Assert.True(session.InputPeakLevel < .001f);
        audio.PlayBlocks(1);
        Assert.True(session.InputPeakLevel > .01f);
    }

    [Theory]
    [InlineData(.5)]
    [InlineData(.75)]
    public void Demo_SlowPlaybackStaysInSyncForTheFullSong(double speed)
    {
        var song = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.OpenStringsWarmup, generateBackingMidi: false);
        var samples = new float[(int)((song.DurationSec / speed + 2) * SampleRate)];
        new DemoGuitarTrack(song.Events, SampleRate).Render(samples, 0, speed);
        using var backend = new FileBackend(samples, SampleRate);
        var config = new SessionConfig(new AudioConfig(AudioBackendType.File, SampleRate: SampleRate),
            new JudgeOptions(), Speed: speed, MetronomeEnabled: false, BackingEnabled: false);
        using var session = new GameSession(song, config, backend);
        var result = session.RunOfflineToCompletion(backend);
        Assert.True(result.AccuracyPercent >= 95, $"Speed {speed:P0}, accuracy {result.AccuracyPercent:F1}%");
    }

    [Fact]
    public void Demo_HalfSpeedKeepsThePitchAndDoesNotRestartTheRingingNote()
    {
        var song = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.OpenStringsWarmup, generateBackingMidi: false);
        var demo = new DemoGuitarTrack(song.Events, SampleRate);
        var normal = new float[4096];
        var changed = new float[4096];
        double start = song.Events[1].TimeSec;
        demo.Render(normal, start, 1);
        demo.Render(changed.AsSpan(0, 2048), start, .5);
        demo.Render(changed.AsSpan(2048), start + 1024.0 / SampleRate, .75);
        Assert.Contains(normal, x => Math.Abs(x) > .01f);
        Assert.Equal(normal, changed);
    }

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
    public void E2E_DropDPowerChords_PlayedOnEStandardGuitar_AcceptedInNormalAndRejectedInHardcore()
    {
        var dropDSong = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.PowerChordsRiff, generateBackingMidi: false);

        // Render audio as if the player played the exact chart frets on an E Standard guitar.
        var eStandardPerformedSong = new Song
        {
            Title = dropDSong.Title,
            Tuning = Tuning.EStandard,
            TempoMap = dropDSong.TempoMap,
            Events = dropDSong.Events.Select(ev => ev with
            {
                Notes = ev.Notes.Select(n => n with { Midi = Tuning.EStandard.GetMidi(n.StringIndex, n.Fret) }).ToArray()
            }).ToList(),
            Sections = dropDSong.Sections,
            DurationSec = dropDSong.DurationSec
        };

        var perf = SyntheticGuitar.RenderSong(eStandardPerformedSong, new GuitarRenderOptions(
            SampleRate: SampleRate,
            DistortionDrive: 1.8f,
            StrumStaggerMs: 6.0,
            MaxTimingJitterMs: 8.0,
            Seed: 405));

        using var normalBackend = new FileBackend(perf.Samples, SampleRate, realTimePacing: false);
        var normalCfg = new SessionConfig(
            new AudioConfig(AudioBackendType.File, SampleRate: SampleRate),
            JudgeOptions.FromPreset(DifficultyPreset.Normal),
            MetronomeEnabled: false,
            BackingEnabled: false);
        using var normalSession = new GameSession(dropDSong, normalCfg, normalBackend);
        var normalResult = normalSession.RunOfflineToCompletion(normalBackend);

        Assert.True(normalResult.AccuracyPercent >= 90.0,
            $"Expected >= 90% accuracy for Drop D played on E Standard in Normal mode, got {normalResult.AccuracyPercent:F1}% (P={normalResult.PerfectCount}, G={normalResult.GoodCount}, Ok={normalResult.OkCount}, M={normalResult.MissCount}, W={normalResult.WrongNoteCount})");

        using var hardcoreBackend = new FileBackend(perf.Samples, SampleRate, realTimePacing: false);
        var hardcoreCfg = new SessionConfig(
            new AudioConfig(AudioBackendType.File, SampleRate: SampleRate),
            JudgeOptions.FromPreset(DifficultyPreset.Hardcore),
            MetronomeEnabled: false,
            BackingEnabled: false);
        using var hardcoreSession = new GameSession(dropDSong, hardcoreCfg, hardcoreBackend);
        var hardcoreResult = hardcoreSession.RunOfflineToCompletion(hardcoreBackend);

        Assert.True(hardcoreResult.AccuracyPercent < 50.0,
            $"Expected < 50% accuracy for Drop D played on E Standard in Hardcore mode, got {hardcoreResult.AccuracyPercent:F1}%");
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

    [Fact]
    public void E2E_DeadNotes_SingleStrumAndMixedOctave_RecognizedCleanly()
    {
        const string tex = """
            \title "Dead Notes Riff"
            \tempo 110
            .
            0.6.4 x.6.4 (x.6 x.5 x.4).4 (5.5 x.4 7.3).4 |
            3.6.4 x.6.4 (x.6 x.5 x.4).4 (7.5 x.4 9.3).4 |
            """;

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
            $"Expected >= 95% accuracy on dead notes riff, got {result.AccuracyPercent:F1}% (P={result.PerfectCount}, G={result.GoodCount}, Ok={result.OkCount}, M={result.MissCount}, W={result.WrongNoteCount})");
    }
}
