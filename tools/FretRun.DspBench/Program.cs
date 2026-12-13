// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using FretRun.Core;
using FretRun.Dsp;
using FretRun.TestKit;

namespace FretRun.DspBench;

internal static class Program
{
    private const int SampleRate = 48000;

    public static int Main(string[] args)
    {
        bool ciGate = args.Contains("--ci", StringComparer.OrdinalIgnoreCase);

        Console.WriteLine("=== FretRun DSP Benchmark ===");
        Console.WriteLine($"SampleRate: {SampleRate} Hz | Mode: {(ciGate ? "CI Quality Gate" : "Interactive")}");
        Console.WriteLine();

        var pitchClean = BenchPitch(distortionDrive: 0f);
        var pitchDist = BenchPitch(distortionDrive: 3.5f);
        var onsetStats = BenchOnsets();
        var chordStats = BenchChords();

        Console.WriteLine("| Benchmark                     | Metric                      | Value        | Gate         |");
        Console.WriteLine("|-------------------------------|-----------------------------|--------------|--------------|");
        Console.WriteLine($"| Pitch B1..E6 (clean)          | Within <=10c                | {pitchClean.Within10CentsPct,10:F1}% | >= 98.0%     |");
        Console.WriteLine($"| Pitch B1..E6 (overdrive)      | Within <=10c                | {pitchDist.Within10CentsPct,10:F1}% | >= 98.0%     |");
        Console.WriteLine($"| Pitch median abs error (clean)| Cents                       | {pitchClean.MedianErrorCents,9:F2}c | <= 5.0c      |");
        Console.WriteLine($"| Onset detection               | Recall                      | {onsetStats.RecallPct,10:F1}% | >= 97.0%     |");
        Console.WriteLine($"| Onset detection               | False positive rate         | {onsetStats.FalsePosPct,10:F1}% | <= 2.0%      |");
        Console.WriteLine($"| Onset timing error            | Median abs error            | {onsetStats.MedianErrorMs,9:F2}ms | <= 5.0ms     |");
        Console.WriteLine($"| Pitch confirm latency         | Median onset->verdict       | {onsetStats.MedianLatencyMs,9:F2}ms | <= 40.0ms    |");
        Console.WriteLine($"| ChordVerifier (24 chords)     | True positive rate          | {chordStats.TruePosPct,10:F1}% | >= 95.0%     |");
        Console.WriteLine($"| ChordVerifier (wrong note)    | Rejection rate              | {chordStats.RejectPct,10:F1}% | >= 90.0%     |");
        Console.WriteLine();

        bool pass = pitchClean.Within10CentsPct >= 98.0
            && pitchDist.Within10CentsPct >= 98.0
            && onsetStats.RecallPct >= 97.0
            && onsetStats.FalsePosPct <= 2.0
            && onsetStats.MedianErrorMs <= 5.0
            && onsetStats.MedianLatencyMs <= 40.0
            && chordStats.TruePosPct >= 95.0
            && chordStats.RejectPct >= 90.0;

        Console.WriteLine(pass ? "RESULT: PASS" : "RESULT: FAIL");
        return (ciGate && !pass) ? 1 : 0;
    }

    private sealed record PitchBenchResult(double Within10CentsPct, double MedianErrorCents);
    private sealed record OnsetBenchResult(double RecallPct, double FalsePosPct, double MedianErrorMs, double MedianLatencyMs);
    private sealed record ChordBenchResult(double TruePosPct, double RejectPct);

    private static PitchBenchResult BenchPitch(float distortionDrive)
    {
        var detector = new PitchDetector(4096);
        var errors = new List<double>();
        int within10 = 0;
        int total = 0;

        // B1 (MIDI 35) through E6 (MIDI 88) = 54 chromatic guitar notes.
        for (int midi = 35; midi <= 88; midi++)
        {
            var opt = new GuitarRenderOptions(
                SampleRate: SampleRate,
                DistortionDrive: distortionDrive,
                NoiseSnrDb: 40f,
                Seed: 100 + midi);

            float[] buf = SyntheticGuitar.RenderSingleNote(midi, durationSec: 0.4, options: opt);
            // Analyze 2048 samples starting 15 ms after onset (post pick transient).
            int start = (int)((opt.LeadingSilenceSec + 0.015) * SampleRate);
            var window = buf.AsSpan(start, 2048);

            var est = detector.Detect(window, SampleRate);
            double err = est.Hz > 0f ? Math.Abs(MusicTheory.CentsFromMidi(est.Hz, midi)) : 999.0;
            errors.Add(err);
            if (err <= 10.0)
            {
                within10++;
            }

            total++;
        }

        errors.Sort();
        return new PitchBenchResult((within10 * 100.0) / total, errors[errors.Count / 2]);
    }

    private static OnsetBenchResult BenchOnsets()
    {
        var events = new List<ChartEvent>();
        int[] midiSeq = [40, 43, 45, 47, 50, 52, 55, 57, 59, 62, 64, 67, 69, 71, 74, 76, 40, 45, 50, 55, 59, 64, 48, 53, 57, 60, 65, 69, 72, 76, 42, 47, 51, 54, 58, 63, 66, 70, 75, 78];
        double t = 0.5;
        for (int i = 0; i < midiSeq.Length; i++)
        {
            var note = new ChartNote(t, 0.30, 0, 0, midiSeq[i], []);
            events.Add(new ChartEvent(i, t, 0.30, [note], null, i / 4, i % 4));
            t += 0.36;
        }

        var song = new Song
        {
            Title = "Bench Sequence",
            Tuning = Tuning.EStandard,
            TempoMap = [new TempoPoint(0, 120, 4, 4)],
            Events = events,
            Sections = [new Section("All", 0, t + 0.5, 0, events.Count / 4)],
            DurationSec = t + 0.5
        };

        var perf = SyntheticGuitar.RenderSong(song, new GuitarRenderOptions(
            SampleRate: SampleRate,
            NoiseSnrDb: 38f,
            Seed: 777));

        var pipeline = new GuitarDspPipeline(SampleRate);
        int hop = pipeline.HopSize;
        var detectedOnsets = new List<double>();
        var latencies = new List<double>();

        for (int pos = 0; pos + hop <= perf.Samples.Length; pos += hop)
        {
            pipeline.ProcessHop(
                perf.Samples.AsSpan(pos, hop),
                pos,
                out bool hasOnset,
                out var onset,
                out bool hasNote,
                out var note);

            if (hasOnset)
            {
                detectedOnsets.Add(onset.TimeSec);
            }

            if (hasNote)
            {
                latencies.Add(note.ConfirmationLatencyMs);
            }
        }

        int matched = 0;
        var timingErrorsMs = new List<double>();
        bool[] used = new bool[detectedOnsets.Count];

        foreach (var gt in perf.GroundTruth)
        {
            int bestIdx = -1;
            double bestErr = double.MaxValue;
            for (int j = 0; j < detectedOnsets.Count; j++)
            {
                if (used[j])
                {
                    continue;
                }

                double errMs = Math.Abs((detectedOnsets[j] - gt.ActualTimeSec) * 1000.0);
                if (errMs < bestErr && errMs <= 30.0)
                {
                    bestErr = errMs;
                    bestIdx = j;
                }
            }

            if (bestIdx >= 0)
            {
                used[bestIdx] = true;
                matched++;
                timingErrorsMs.Add(bestErr);
            }
        }

        int falsePos = used.Count(u => !u);
        double recall = (matched * 100.0) / perf.GroundTruth.Count;
        double fpRate = detectedOnsets.Count > 0 ? (falsePos * 100.0) / detectedOnsets.Count : 0.0;

        timingErrorsMs.Sort();
        latencies.Sort();
        double medErr = timingErrorsMs.Count > 0 ? timingErrorsMs[timingErrorsMs.Count / 2] : 999.0;
        double medLat = latencies.Count > 0 ? latencies[latencies.Count / 2] : 999.0;

        return new OnsetBenchResult(recall, fpRate, medErr, medLat);
    }

    private static ChordBenchResult BenchChords()
    {
        var verifier = new ChordVerifier();
        (string Name, int[] Notes, int[] WrongNotes)[] chords =
        [
            ("Em",  [40, 47, 52, 55, 59, 64], [40, 47, 52, 56, 59, 64]), // Em vs E major (1 semitone diff)
            ("E",   [40, 47, 52, 56, 59, 64], [40, 47, 52, 55, 59, 64]),
            ("Am",  [45, 52, 57, 60, 64],     [45, 52, 57, 61, 64]),
            ("A",   [45, 52, 57, 61, 64],     [45, 52, 57, 60, 64]),
            ("C",   [48, 52, 55, 60, 64],     [48, 51, 55, 60, 64]),
            ("G",   [43, 47, 50, 55, 59, 67], [43, 46, 50, 55, 59, 67]),
            ("D",   [50, 57, 62, 66],         [50, 57, 62, 65]),
            ("Dm",  [50, 57, 62, 65],         [50, 57, 62, 66]),
            ("F",   [41, 48, 53, 57, 60, 65], [41, 48, 53, 56, 60, 65]),
            ("Fm",  [41, 48, 53, 56, 60, 65], [41, 48, 53, 57, 60, 65]),
            ("Bm",  [47, 54, 59, 62, 66],     [47, 54, 59, 63, 66]),
            ("B",   [47, 54, 59, 63, 66],     [47, 54, 59, 62, 66]),
            ("Gm",  [43, 50, 55, 58, 62, 67], [43, 50, 55, 59, 62, 67]),
            ("Cm",  [48, 55, 60, 63, 67],     [48, 55, 60, 64, 67]),
            ("E7",  [40, 47, 50, 56, 59, 64], [40, 47, 51, 56, 59, 64]),
            ("A7",  [45, 52, 55, 61, 64],     [45, 52, 56, 61, 64]),
            ("D7",  [50, 57, 60, 66],         [50, 57, 61, 66]),
            ("G7",  [43, 47, 50, 55, 59, 65], [43, 47, 50, 55, 59, 66]),
            ("E5",  [40, 47, 52],             [40, 46, 52]),
            ("A5",  [45, 52, 57],             [45, 51, 57]),
            ("G5",  [43, 50, 55],             [43, 49, 55]),
            ("D5",  [50, 57, 62],             [50, 56, 62]),
            ("C5",  [48, 55, 60],             [48, 54, 60]),
            ("B5",  [47, 54, 59],             [47, 53, 59])
        ];

        int tp = 0;
        int tn = 0;
        for (int i = 0; i < chords.Length; i++)
        {
            var opt = new GuitarRenderOptions(SampleRate: SampleRate, StrumStaggerMs: 8.0, NoiseSnrDb: 40f, Seed: 300 + i);
            float[] goodBuf = SyntheticGuitar.RenderChord(chords[i].Notes, 0.7, opt);
            float[] badBuf = SyntheticGuitar.RenderChord(chords[i].WrongNotes, 0.7, opt);

            // Analyze 4096 samples ~70 ms after strum start so all strings are ringing.
            int start = (int)((opt.LeadingSilenceSec + 0.07) * SampleRate);
            var goodRes = verifier.Verify(goodBuf.AsSpan(start, 4096), SampleRate, chords[i].Notes);
            var badRes = verifier.Verify(badBuf.AsSpan(start, 4096), SampleRate, chords[i].Notes);

            if (goodRes.IsMatch)
            {
                tp++;
            }

            if (!badRes.IsMatch)
            {
                tn++;
            }
        }

        return new ChordBenchResult((tp * 100.0) / chords.Length, (tn * 100.0) / chords.Length);
    }
}
