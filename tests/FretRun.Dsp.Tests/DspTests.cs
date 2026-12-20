// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;
using FretRun.Dsp;
using FretRun.TestKit;
using Xunit;

namespace FretRun.Dsp.Tests;

public sealed class DspTests
{
    private const int SampleRate = 48000;

    [Theory]
    [InlineData(48000, 9, .3, 1)]
    [InlineData(44100, 32, .65, .06)]
    public void ExercisesRecognizeFiveRepeatedStrums(int rate, int staggerMs, double interval, double gain)
    {
        int[] notes = [40, 47, 52, 55, 59, 64];
        var input = new float[(int)((5 * interval + 1) * rate)];
        for (int hit = 0; hit < 5; hit++)
        {
            var strum = SyntheticGuitar.RenderChord(notes, .55, new GuitarRenderOptions(
                SampleRate: rate, LeadingSilenceSec: 0, StrumStaggerMs: staggerMs, Seed: 80 + hit));
            int offset = (int)((.15 + hit * interval) * rate);
            for (int i = 0; i < strum.Length; i++) input[offset + i] += strum[i] * (float)gain;
        }
        var detector = new ExerciseDetector(rate);
        var attempts = new List<ExerciseAttempt>();
        for (int i = 0; i + detector.HopSize <= input.Length; i += detector.HopSize)
            if (detector.ProcessHop(input.AsSpan(i, detector.HopSize), notes) is { } attempt) attempts.Add(attempt);
        Assert.True(attempts.Count == 5 && attempts.All(a => a.Correct), string.Join(", ", attempts));
    }

    [Fact]
    public void ExerciseDetector_RejectsSingleOpenStringAsEm()
    {
        int[] notes = [40, 47, 52, 55, 59, 64];
        float[] input = SyntheticGuitar.RenderChord([40], .55);
        var detector = new ExerciseDetector(SampleRate);
        var attempts = new List<ExerciseAttempt>();
        for (int i = 0; i + detector.HopSize <= input.Length; i += detector.HopSize)
            if (detector.ProcessHop(input.AsSpan(i, detector.HopSize), notes) is { } attempt) attempts.Add(attempt);

        Assert.False(Assert.Single(attempts).Correct, string.Join(", ", attempts));
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(3.5f)]
    public void PitchDetector_AllNotes_B1ToE6_Within10CentsAtLeast98Percent(float distortionDrive)
    {
        var detector = new PitchDetector(4096);
        int pass = 0;
        int total = 0;

        for (int midi = 35; midi <= 88; midi++)
        {
            var opt = new GuitarRenderOptions(
                SampleRate: SampleRate,
                DistortionDrive: distortionDrive,
                NoiseSnrDb: 40f,
                Seed: 500 + midi);

            float[] buf = SyntheticGuitar.RenderSingleNote(midi, 0.4, opt);
            int start = (int)((opt.LeadingSilenceSec + 0.015) * SampleRate);
            var est = detector.Detect(buf.AsSpan(start, 2048), SampleRate);

            total++;
            if (est.Hz > 0f && Math.Abs(MusicTheory.CentsFromMidi(est.Hz, midi)) <= 10.0)
            {
                pass++;
            }
        }

        double rate = (pass * 100.0) / total;
        Assert.True(rate >= 98.0, $"Expected >= 98% notes within 10 cents (drive={distortionDrive}), got {rate:F1}% ({pass}/{total}).");
    }

    [Fact]
    public void TunerEngine_OpenStrings_AccurateWithin3Cents()
    {
        var tuner = new TunerEngine(SampleRate, 4096);
        foreach (int midi in Tuning.EStandard.OpenStringMidi)
        {
            tuner.Reset();
            var opt = new GuitarRenderOptions(SampleRate: SampleRate, Seed: 100 + midi);
            float[] buf = SyntheticGuitar.RenderSingleNote(midi, 0.5, opt);

            int start = (int)((opt.LeadingSilenceSec + 0.03) * SampleRate);
            tuner.PushSamples(buf.AsSpan(start, 4096));
            var reading = tuner.Analyze();

            Assert.True(reading.HasSignal, $"No signal for MIDI {midi}");
            Assert.Equal(midi, reading.NearestMidi);
            Assert.True(MathF.Abs(reading.Cents) <= 3.0f, $"Expected <= 3c for {MusicTheory.MidiToNoteName(midi)}, got {reading.Cents:F2}c");
        }
    }

    [Fact]
    public void OnsetDetector_RecallFalsePositivesAndTimingAccuracy()
    {
        var events = new List<ChartEvent>();
        int[] notes = [40, 45, 50, 55, 59, 64, 67, 64, 59, 55, 50, 45, 40, 43, 47, 52, 57, 62, 66, 71];
        double t = 0.5;
        for (int i = 0; i < notes.Length; i++)
        {
            events.Add(new ChartEvent(i, t, 0.28, [new ChartNote(t, 0.28, 0, 0, notes[i], [])], null, i / 4, i % 4));
            t += 0.35;
        }

        var song = new Song
        {
            Title = "Onset Test",
            Tuning = Tuning.EStandard,
            TempoMap = [new TempoPoint(0, 120, 4, 4)],
            Events = events,
            Sections = [new Section("All", 0, t + 0.5, 0, 5)],
            DurationSec = t + 0.5
        };

        var perf = SyntheticGuitar.RenderSong(song, new GuitarRenderOptions(SampleRate: SampleRate, NoiseSnrDb: 38f, Seed: 99));
        var pipeline = new GuitarDspPipeline(SampleRate);

        var detected = new List<double>();
        var latencies = new List<double>();
        for (int pos = 0; pos + pipeline.HopSize <= perf.Samples.Length; pos += pipeline.HopSize)
        {
            pipeline.ProcessHop(perf.Samples.AsSpan(pos, pipeline.HopSize), pos, out bool hasOnset, out var onset, out bool hasNote, out var note);
            if (hasOnset)
            {
                detected.Add(onset.TimeSec);
            }

            if (hasNote)
            {
                latencies.Add(note.ConfirmationLatencyMs);
            }
        }

        int hits = 0;
        var errsMs = new List<double>();
        bool[] used = new bool[detected.Count];
        foreach (var gt in perf.GroundTruth)
        {
            int best = -1;
            double bestErr = double.MaxValue;
            for (int j = 0; j < detected.Count; j++)
            {
                if (used[j])
                {
                    continue;
                }

                double e = Math.Abs((detected[j] - gt.ActualTimeSec) * 1000.0);
                if (e < bestErr && e <= 30.0)
                {
                    bestErr = e;
                    best = j;
                }
            }

            if (best >= 0)
            {
                used[best] = true;
                hits++;
                errsMs.Add(bestErr);
            }
        }

        double recall = (hits * 100.0) / perf.GroundTruth.Count;
        double fpRate = detected.Count > 0 ? (used.Count(u => !u) * 100.0) / detected.Count : 0.0;
        errsMs.Sort();
        latencies.Sort();

        Assert.True(recall >= 97.0, $"Onset recall {recall:F1}% < 97%");
        Assert.True(fpRate <= 2.0, $"Onset false positive rate {fpRate:F1}% > 2%");
        Assert.True(errsMs[errsMs.Count / 2] <= 5.0, $"Median onset error {errsMs[errsMs.Count / 2]:F2}ms > 5ms");
        Assert.True(latencies[latencies.Count / 2] <= 40.0, $"Median confirm latency {latencies[latencies.Count / 2]:F2}ms > 40ms");
    }

    [Fact]
    public void ChordVerifier_20PlusChords_AcceptsValidAndRejectsSingleWrongNote()
    {
        var verifier = new ChordVerifier();
        (string Name, int[] Good, int[] Bad)[] cases =
        [
            ("Em", [40, 47, 52, 55, 59, 64], [40, 47, 52, 56, 59, 64]),
            ("E",  [40, 47, 52, 56, 59, 64], [40, 47, 52, 55, 59, 64]),
            ("Am", [45, 52, 57, 60, 64],     [45, 52, 57, 61, 64]),
            ("A",  [45, 52, 57, 61, 64],     [45, 52, 57, 60, 64]),
            ("C",  [48, 52, 55, 60, 64],     [48, 51, 55, 60, 64]),
            ("G",  [43, 47, 50, 55, 59, 67], [43, 46, 50, 55, 59, 67]),
            ("D",  [50, 57, 62, 66],         [50, 57, 62, 65]),
            ("Dm", [50, 57, 62, 65],         [50, 57, 62, 66]),
            ("F",  [41, 48, 53, 57, 60, 65], [41, 48, 53, 56, 60, 65]),
            ("Fm", [41, 48, 53, 56, 60, 65], [41, 48, 53, 57, 60, 65]),
            ("Bm", [47, 54, 59, 62, 66],     [47, 54, 59, 63, 66]),
            ("B",  [47, 54, 59, 63, 66],     [47, 54, 59, 62, 66]),
            ("Gm", [43, 50, 55, 58, 62, 67], [43, 50, 55, 59, 62, 67]),
            ("Cm", [48, 55, 60, 63, 67],     [48, 55, 60, 64, 67]),
            ("E7", [40, 47, 50, 56, 59, 64], [40, 47, 51, 56, 59, 64]),
            ("A7", [45, 52, 55, 61, 64],     [45, 52, 56, 61, 64]),
            ("D7", [50, 57, 60, 66],         [50, 57, 61, 66]),
            ("G7", [43, 47, 50, 55, 59, 65], [43, 47, 50, 55, 59, 66]),
            ("E5", [40, 47, 52],             [40, 46, 52]),
            ("A5", [45, 52, 57],             [45, 51, 57]),
            ("G5", [43, 50, 55],             [43, 49, 55]),
            ("D5", [50, 57, 62],             [50, 56, 62])
        ];

        int tp = 0;
        int tn = 0;
        for (int i = 0; i < cases.Length; i++)
        {
            var opt = new GuitarRenderOptions(SampleRate: SampleRate, StrumStaggerMs: 8.0, Seed: 700 + i);
            float[] goodBuf = SyntheticGuitar.RenderChord(cases[i].Good, 0.7, opt);
            float[] badBuf = SyntheticGuitar.RenderChord(cases[i].Bad, 0.7, opt);
            int start = (int)((opt.LeadingSilenceSec + 0.07) * SampleRate);

            if (verifier.Verify(goodBuf.AsSpan(start, 4096), SampleRate, cases[i].Good).IsMatch)
            {
                tp++;
            }

            if (!verifier.Verify(badBuf.AsSpan(start, 4096), SampleRate, cases[i].Good).IsMatch)
            {
                tn++;
            }
        }

        double tpRate = (tp * 100.0) / cases.Length;
        double tnRate = (tn * 100.0) / cases.Length;
        Assert.True(tpRate >= 95.0, $"Chord TP rate {tpRate:F1}% < 95%");
        Assert.True(tnRate >= 90.0, $"Chord rejection rate {tnRate:F1}% < 90%");
    }

    [Fact]
    public void TechniqueAnalyzer_DetectsBendSlideVibratoAndLegato()
    {
        var detector = new PitchDetector(2048);

        // 1. Bend (+2 semitones on G3 = MIDI 55)
        float[] bendBuf = SyntheticGuitar.RenderSingleNote(55, 0.8, new GuitarRenderOptions(SampleRate: SampleRate, Seed: 1), bendSemitones: 2f);
        var bendFrames = ExtractPitchCurve(detector, bendBuf, 0.25, 0.72);
        Assert.True(TechniqueAnalyzer.Evaluate(Technique.Bend, 55, bendFrames, bendSemitones: 2f).Detected);

        // 2. Slide Up (+3 semitones)
        float[] slideUpBuf = SyntheticGuitar.RenderSingleNote(52, 0.8, new GuitarRenderOptions(SampleRate: SampleRate, Seed: 2), slideSemitones: 3f);
        var slideUpFrames = ExtractPitchCurve(detector, slideUpBuf, 0.25, 0.72);
        Assert.True(TechniqueAnalyzer.Evaluate(Technique.SlideUp, 52, slideUpFrames).Detected);

        // 3. Slide Down (-3 semitones)
        float[] slideDownBuf = SyntheticGuitar.RenderSingleNote(59, 0.8, new GuitarRenderOptions(SampleRate: SampleRate, Seed: 3), slideSemitones: -3f);
        var slideDownFrames = ExtractPitchCurve(detector, slideDownBuf, 0.25, 0.72);
        Assert.True(TechniqueAnalyzer.Evaluate(Technique.SlideDown, 59, slideDownFrames).Detected);

        // 4. Vibrato
        float[] vibBuf = SyntheticGuitar.RenderSingleNote(60, 1.0, new GuitarRenderOptions(SampleRate: SampleRate, Seed: 4), vibrato: true);
        var vibFrames = ExtractPitchCurve(detector, vibBuf, 0.28, 0.90);
        Assert.True(TechniqueAnalyzer.Evaluate(Technique.Vibrato, 60, vibFrames).Detected);

        // 5. HammerOn / PullOff legato attack ratio
        Assert.True(TechniqueAnalyzer.Evaluate(Technique.HammerOn, 57, [], attackStrength: 0.4f, referencePluckStrength: 1.0f).Detected);
        Assert.True(TechniqueAnalyzer.Evaluate(Technique.PullOff, 55, [], attackStrength: 0.45f, referencePluckStrength: 1.0f).Detected);
    }

    [Fact]
    public void SpscRingBuffer_WrapAroundIntegrity()
    {
        var rb = new SpscRingBuffer(256);
        float[] src = Enumerable.Range(0, 1000).Select(i => (float)i).ToArray();
        float[] dst = new float[1000];
        int written = 0;
        int read = 0;

        while (read < 1000)
        {
            if (written < 1000)
            {
                int chunk = Math.Min(73, 1000 - written);
                written += rb.Write(src.AsSpan(written, chunk));
            }

            int rChunk = Math.Min(41, 1000 - read);
            read += rb.Read(dst.AsSpan(read, rChunk));
        }

        Assert.Equal(src, dst);
    }

    [Fact]
    public void Pedalboard_ChangesAudioWithOrderAndSupportsRepeatedEffectsWithoutCallbackAllocations()
    {
        var signal = SyntheticGuitar.RenderSingleNote(48, .55, new GuitarRenderOptions(SampleRate: SampleRate));
        var drive = new PedalSettings(PedalModel.Rat, true, .75f, .65f, .9f);
        var tremolo = new PedalSettings(PedalModel.Tremolo, true, 5, .9f, 1);
        var echo = new PedalSettings(PedalModel.DigitalDelay, true, 100, .4f, .4f);
        var basePreset = TonePresetLibrary.CleanSparkle;
        float[] Render(PedalSettings a, PedalSettings b, PedalSettings c)
        {
            var amp = new GuitarAmpEngine(SampleRate);
            amp.SetPreset(basePreset with { Pedalboard = [a, b, echo, c, default] });
            var output = new float[signal.Length * 2];
            amp.ProcessAndMixStereo(signal.AsSpan(0, 128), output.AsSpan(0, 256));
            long before = GC.GetAllocatedBytesForCurrentThread();
            amp.ProcessAndMixStereo(signal.AsSpan(128), output.AsSpan(256));
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0, allocated);
            Assert.All(output, value => Assert.InRange(value, -.96f, .96f));
            return output;
        }

        var first = Render(drive, tremolo, echo);
        var swapped = Render(tremolo, drive, echo);
        var single = Render(drive, tremolo, default);
        Assert.True(first.Zip(swapped, (a, b) => Math.Abs(a - b)).Max() > .01f);
        Assert.True(first.Zip(single, (a, b) => Math.Abs(a - b)).Max() > .01f);
    }

    [Fact]
    public void GuitarAmpEngine_AllFactoryPresets_ProduceCleanBoundedStereoOutput()
    {
        float[] di = SyntheticGuitar.RenderChord([40, 47, 52], 0.5, new GuitarRenderOptions(SampleRate: SampleRate, Seed: 77));
        var amp = new GuitarAmpEngine(SampleRate) { MonitoringEnabled = true, MonitorVolume = 0.9f };
        float[] stereo = new float[di.Length * 2];

        foreach (var preset in TonePresetLibrary.All)
        {
            amp.Reset();
            amp.SetPreset(preset);
            Array.Clear(stereo);

            // Process in realistic 128-sample RT audio blocks.
            for (int pos = 0; pos + 128 <= di.Length; pos += 128)
            {
                amp.ProcessAndMixStereo(di.AsSpan(pos, 128), stereo.AsSpan(pos * 2, 256));
            }

            double sumSq = 0.0;
            float maxAbs = 0f;
            for (int i = 0; i < stereo.Length; i++)
            {
                float v = stereo[i];
                Assert.False(float.IsNaN(v) || float.IsInfinity(v), $"NaN/Inf in preset {preset.Id}");
                float a = MathF.Abs(v);
                if (a > maxAbs) maxAbs = a;
                sumSq += v * v;
            }

            float rms = MathF.Sqrt((float)(sumSq / stereo.Length));
            Assert.True(rms > 0.01f, $"Preset {preset.Id} produced near-silent output (rms={rms:F5})");
            Assert.True(maxAbs <= 0.99f, $"Preset {preset.Id} exceeded limiter ceiling (max={maxAbs:F3})");
        }
    }

    [Fact]
    public void GuidedTunerController_DropD_GuidesDownFromE2AndAutoAdvancesAll6Strings()
    {
        var tuner = new TunerEngine(SampleRate, 4096);
        var guided = new GuidedTunerController(Tuning.DropD, inTuneToleranceCents: 5.0, holdSecondsToLock: 0.30);

        // 1. Player strikes 6th string currently tuned to E2 (MIDI 40) when song needs Drop D (D2 = MIDI 38).
        float[] e2 = SyntheticGuitar.RenderSingleNote(40, 0.4, new GuitarRenderOptions(SampleRate: SampleRate, Seed: 10));
        tuner.PushSamples(e2.AsSpan((int)(0.28 * SampleRate), 4096));
        var snapFlatCheck = guided.Update(tuner.Analyze(), 0.05);
        Assert.Equal("D2", snapFlatCheck.TargetNoteName);
        Assert.Equal("↓↓", snapFlatCheck.DirectionHint); // Must tell player to tune DOWN!
        Assert.False(guided.AllStringsTuned);

        // 2. Now tune all 6 Drop-D strings in sequence (D2, A2, D3, G3, B3, E4) and verify auto-lock & auto-advance.
        for (int s = 0; s < Tuning.DropD.StringCount; s++)
        {
            int targetMidi = Tuning.DropD.GetMidi(s, 0);
            tuner.Reset();
            float[] noteBuf = SyntheticGuitar.RenderSingleNote(targetMidi, 0.4, new GuitarRenderOptions(SampleRate: SampleRate, Seed: 20 + s));
            tuner.PushSamples(noteBuf.AsSpan((int)(0.28 * SampleRate), 4096));
            var reading = tuner.Analyze();

            // Hold note for 0.40s (> 0.30s lock duration) in 0.05s steps.
            for (int step = 0; step < 8; step++)
            {
                guided.Update(reading, 0.05);
            }
        }

        Assert.True(guided.AllStringsTuned);
    }

    private static PitchFrame[] ExtractPitchCurve(PitchDetector detector, float[] buf, double startSec, double durationSec)
    {
        var frames = new List<PitchFrame>();
        int startSample = (int)(startSec * SampleRate);
        int endSample = Math.Min(buf.Length - 2048, (int)((startSec + durationSec) * SampleRate));
        for (int pos = startSample; pos <= endSample; pos += 1024)
        {
            var est = detector.Detect(buf.AsSpan(pos, 2048), SampleRate);
            frames.Add(new PitchFrame(pos / (double)SampleRate, est.Hz, est.Confidence));
        }

        return frames.ToArray();
    }
}
