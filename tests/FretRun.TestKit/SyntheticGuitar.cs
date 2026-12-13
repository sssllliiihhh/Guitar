// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;

namespace FretRun.TestKit;

public sealed record GuitarRenderOptions(
    int SampleRate = 48000,
    float DistortionDrive = 0f,          // 0 = clean DI, 2..6 = soft-clip overdrive
    float Hum50HzAmplitude = 0f,         // e.g., 0.005f for mains hum
    float NoiseSnrDb = 60f,              // 60 = very clean, 25..35 = noisy room/cable
    float MaxDetuneCents = 0f,           // random per-note detune ±cents
    double MaxTimingJitterMs = 0.0,      // random per-event timing jitter ±ms
    double StrumStaggerMs = 12.0,        // delay between strings in a chord strum
    double MissProbability = 0.0,        // fraction of events intentionally skipped
    double WrongNoteProbability = 0.0,   // fraction of events played 2 semitones off
    double LateErrorProbability = 0.0,   // fraction of events played 180 ms late
    int Seed = 42,
    double LeadingSilenceSec = 0.25,
    double TrailingSilenceSec = 0.8);

public sealed record GroundTruthEvent(
    int EventIndex,
    double ExpectedTimeSec,
    double ActualTimeSec,
    int[] ExpectedMidi,
    int[] ActualMidi,
    bool IsMissed,
    bool IsWrongNote,
    bool IsLateError);

public sealed record RenderedPerformance(
    float[] Samples,
    int SampleRate,
    IReadOnlyList<GroundTruthEvent> GroundTruth);

/// <summary>
/// Synthetic electric guitar generator based on fractional-delay Karplus-Strong synthesis
/// with optional overdrive distortion, mains hum, noise, strum stagger, pitch detune,
/// timing jitter, and guitar techniques (bend, slide, vibrato, hammer-on/pull-off).
/// Enables deterministic automated DSP and E2E testing without physical hardware.
/// </summary>
public static class SyntheticGuitar
{
    /// <summary>
    /// Synthesizes a single plucked guitar string using fractional-delay Karplus-Strong
    /// (accurate to &lt; 0.2 cents across B1–E6) and adds it into <paramref name="output"/>.
    /// </summary>
    public static void MixPluckedNote(
        Span<float> output,
        int startSample,
        int durationSamples,
        double frequencyHz,
        int sampleRate,
        float amplitude = 0.55f,
        Random? rng = null,
        float pickSharpness = 1.0f,
        float bendSemitones = 0f,
        float slideSemitones = 0f,
        bool vibrato = false)
    {
        if (frequencyHz < 40.0 || frequencyHz > 2500.0 || durationSamples <= 0 || startSample >= output.Length)
        {
            return;
        }

        rng ??= new Random(12345);
        int endSample = Math.Min(output.Length, startSample + durationSamples);
        int len = endSample - Math.Max(0, startSample);
        if (len <= 0)
        {
            return;
        }

        // For pitch-modulated techniques (bend, slide, vibrato), use additive harmonic guitar model
        // so pitch glides smoothly without Karplus-Strong delay-line artifacts.
        if (MathF.Abs(bendSemitones) > 0.05f || MathF.Abs(slideSemitones) > 0.05f || vibrato)
        {
            MixHarmonicTechniqueNote(
                output,
                startSample,
                durationSamples,
                frequencyHz,
                sampleRate,
                amplitude,
                pickSharpness,
                bendSemitones,
                slideSemitones,
                vibrato,
                rng);
            return;
        }

        // Exact fractional delay Karplus-Strong:
        // Averaging delayLine[idx] (delay L) and delayLine[idx+1] (delay L-1) gives delay L - 0.5.
        // Adding first-order all-pass with delay `frac` gives total period L - 0.5 + frac = sr / f.
        // Therefore L + frac = (sr / f) + 0.5.
        double exactDelay = (sampleRate / frequencyHz) + 0.5;
        int intDelay = Math.Max(3, (int)Math.Floor(exactDelay));
        double frac = exactDelay - intDelay;
        if (frac < 0.15)
        {
            // Keep all-pass delay in [0.15, 1.15] for optimal flat phase response.
            intDelay--;
            frac += 1.0;
        }

        // First-order all-pass coefficient for exact fractional delay compensation.
        double allpassC = (1.0 - frac) / (1.0 + frac);

        float[] delayLine = new float[intDelay + 2];
        // Filtered noise burst simulating pick pluck (warmer for legato when pickSharpness < 1).
        double prevNoise = 0.0;
        double smoothAlpha = Math.Clamp(0.25 + 0.65 * pickSharpness, 0.2, 0.95);
        for (int i = 0; i < intDelay; i++)
        {
            double white = rng.NextDouble() * 2.0 - 1.0;
            prevNoise = smoothAlpha * white + (1.0 - smoothAlpha) * prevNoise;
            delayLine[i] = (float)prevNoise;
        }

        // Remove DC from initial excitation.
        float mean = 0f;
        for (int i = 0; i < intDelay; i++)
        {
            mean += delayLine[i];
        }

        mean /= intDelay;
        for (int i = 0; i < intDelay; i++)
        {
            delayLine[i] -= mean;
        }

        // Frequency-dependent decay so low strings sustain naturally and high strings ring cleanly.
        double decay = frequencyHz < 160.0 ? 0.9985 : (frequencyHz < 450.0 ? 0.9972 : 0.9955);

        int idx = 0;
        double prevFiltered = 0.0;
        double apPrevIn = 0.0;
        double apPrevOut = 0.0;

        int attackSamples = Math.Max(8, (int)(sampleRate * (pickSharpness < 0.7f ? 0.006 : 0.0015)));
        int releaseSamples = Math.Min(len / 4, (int)(sampleRate * 0.025));

        for (int i = 0; i < len; i++)
        {
            int outIdx = startSample + i;
            if (outIdx < 0)
            {
                continue;
            }

            int nextIdx = (idx + 1) % intDelay;
            double avg = 0.5 * (delayLine[idx] + delayLine[nextIdx]);
            double damped = avg * decay;

            // Fractional delay all-pass filter: y[n] = c * x[n] + x[n-1] - c * y[n-1]
            double apOut = allpassC * damped + apPrevIn - allpassC * apPrevOut;
            apPrevIn = damped;
            apPrevOut = apOut;
            prevFiltered = apOut;

            delayLine[idx] = (float)prevFiltered;
            idx = nextIdx;

            float env = 1f;
            if (i < attackSamples)
            {
                env = i / (float)attackSamples;
            }
            else if (i > len - releaseSamples && releaseSamples > 0)
            {
                env = (len - i) / (float)releaseSamples;
            }

            // Add a crisp pick transient on the very first 2 ms for picked attacks.
            float pickClick = (i < sampleRate / 500 && pickSharpness >= 0.8f)
                ? (float)((rng.NextDouble() * 2.0 - 1.0) * 0.25 * pickSharpness * (1.0 - i / (sampleRate / 500.0)))
                : 0f;

            output[outIdx] += (float)(prevFiltered * amplitude * env) + pickClick * amplitude;
        }
    }

    private static void MixHarmonicTechniqueNote(
        Span<float> output,
        int startSample,
        int durationSamples,
        double baseHz,
        int sampleRate,
        float amplitude,
        float pickSharpness,
        float bendSemitones,
        float slideSemitones,
        bool vibrato,
        Random rng)
    {
        int endSample = Math.Min(output.Length, startSample + durationSamples);
        int len = endSample - Math.Max(0, startSample);
        double phase = 0.0;
        double[] harmonicWeights = [1.0, 0.62, 0.38, 0.22, 0.12, 0.06];
        int attackSamples = Math.Max(16, (int)(sampleRate * (pickSharpness < 0.7f ? 0.008 : 0.002)));
        int releaseSamples = Math.Min(len / 4, (int)(sampleRate * 0.025));

        for (int i = 0; i < len; i++)
        {
            int outIdx = startSample + i;
            if (outIdx < 0)
            {
                continue;
            }

            double t = i / (double)sampleRate;
            double progress = i / (double)Math.Max(1, len - 1);
            double semitoneShift = 0.0;

            if (MathF.Abs(bendSemitones) > 0.05f)
            {
                // Hold initial pitch briefly (12%), bend up smoothly to 55%, sustain target pitch.
                double bendProgress = Math.Clamp((progress - 0.12) / 0.43, 0.0, 1.0);
                double smooth = bendProgress * bendProgress * (3.0 - 2.0 * bendProgress);
                semitoneShift += bendSemitones * smooth;
            }

            if (MathF.Abs(slideSemitones) > 0.05f)
            {
                double slideProgress = Math.Clamp((progress - 0.15) / 0.55, 0.0, 1.0);
                semitoneShift += slideSemitones * slideProgress;
            }

            if (vibrato && t > 0.04)
            {
                // 5.5 Hz vibrato, ±38 cents (±0.38 semitones).
                semitoneShift += 0.38 * Math.Sin(2.0 * Math.PI * 5.5 * (t - 0.04));
            }

            double instHz = baseHz * Math.Pow(2.0, semitoneShift / 12.0);
            phase += 2.0 * Math.PI * instHz / sampleRate;

            double sample = 0.0;
            for (int h = 0; h < harmonicWeights.Length; h++)
            {
                double hDecay = Math.Exp(-t * (1.2 + h * 0.85));
                sample += harmonicWeights[h] * hDecay * Math.Sin((h + 1) * phase);
            }

            float env = 1f;
            if (i < attackSamples)
            {
                env = i / (float)attackSamples;
            }
            else if (i > len - releaseSamples && releaseSamples > 0)
            {
                env = (len - i) / (float)releaseSamples;
            }

            float pickNoise = (i < sampleRate / 450 && pickSharpness >= 0.75f)
                ? (float)((rng.NextDouble() * 2.0 - 1.0) * 0.25 * pickSharpness)
                : 0f;

            output[outIdx] += (float)((sample * 0.42 * env + pickNoise) * amplitude);
        }
    }

    /// <summary>
    /// Renders a single MIDI note into a standalone mono float buffer.
    /// </summary>
    public static float[] RenderSingleNote(
        int midi,
        double durationSec = 0.6,
        GuitarRenderOptions? options = null,
        float bendSemitones = 0f,
        float slideSemitones = 0f,
        bool vibrato = false,
        float pickSharpness = 1.0f)
    {
        options ??= new GuitarRenderOptions();
        int sr = options.SampleRate;
        int lead = (int)(options.LeadingSilenceSec * sr);
        int dur = (int)(durationSec * sr);
        int tail = (int)(0.15 * sr);
        float[] buffer = new float[lead + dur + tail];

        var rng = new Random(options.Seed);
        double detune = options.MaxDetuneCents > 0f ? (rng.NextDouble() * 2.0 - 1.0) * options.MaxDetuneCents : 0.0;
        double hz = MusicTheory.MidiToHz(midi + detune / 100.0);

        MixPluckedNote(buffer, lead, dur, hz, sr, 0.55f, rng, pickSharpness, bendSemitones, slideSemitones, vibrato);
        ApplyEffects(buffer, options, rng);
        return buffer;
    }

    /// <summary>
    /// Renders a strummed chord (multiple MIDI notes with realistic stagger) into a mono float buffer.
    /// </summary>
    public static float[] RenderChord(
        ReadOnlySpan<int> midiNotes,
        double durationSec = 0.8,
        GuitarRenderOptions? options = null)
    {
        options ??= new GuitarRenderOptions();
        int sr = options.SampleRate;
        int lead = (int)(options.LeadingSilenceSec * sr);
        int dur = (int)(durationSec * sr);
        int tail = (int)(0.15 * sr);
        float[] buffer = new float[lead + dur + tail];

        var rng = new Random(options.Seed);
        float perStringAmp = 0.72f / MathF.Sqrt(Math.Max(1, midiNotes.Length));
        int staggerSamples = (int)(options.StrumStaggerMs * sr / 1000.0);

        for (int i = 0; i < midiNotes.Length; i++)
        {
            double detune = options.MaxDetuneCents > 0f ? (rng.NextDouble() * 2.0 - 1.0) * options.MaxDetuneCents : 0.0;
            double hz = MusicTheory.MidiToHz(midiNotes[i] + detune / 100.0);
            int start = lead + i * staggerSamples;
            MixPluckedNote(buffer, start, dur, hz, sr, perStringAmp, rng);
        }

        ApplyEffects(buffer, options, rng);
        return buffer;
    }

    /// <summary>
    /// Renders an entire Song chart as a simulated guitarist performance with optional jitter,
    /// detune, distortion, noise, and injected mistakes + ground-truth log.
    /// </summary>
    public static RenderedPerformance RenderSong(Song song, GuitarRenderOptions? options = null)
    {
        options ??= new GuitarRenderOptions();
        int sr = options.SampleRate;
        var rng = new Random(options.Seed);

        double totalSec = Math.Max(song.DurationSec, song.Events.Count > 0 ? song.Events[^1].TimeSec + song.Events[^1].DurationSec : 1.0)
            + options.TrailingSilenceSec;
        int totalSamples = (int)Math.Ceiling(totalSec * sr);
        float[] buffer = new float[Math.Max(sr, totalSamples)];

        var truth = new List<GroundTruthEvent>(song.Events.Count);
        int staggerSamples = (int)(options.StrumStaggerMs * sr / 1000.0);

        for (int i = 0; i < song.Events.Count; i++)
        {
            var ev = song.Events[i];
            int[] expectedMidi = ev.Notes.Select(n => n.Midi).ToArray();

            double roll = rng.NextDouble();
            bool isMiss = roll < options.MissProbability;
            bool isWrong = !isMiss && roll < options.MissProbability + options.WrongNoteProbability;
            bool isLate = !isMiss && !isWrong && roll < options.MissProbability + options.WrongNoteProbability + options.LateErrorProbability;

            if (isMiss)
            {
                truth.Add(new GroundTruthEvent(i, ev.TimeSec, double.NaN, expectedMidi, [], true, false, false));
                continue;
            }

            double jitterSec = options.MaxTimingJitterMs > 0.0
                ? ((rng.NextDouble() * 2.0 - 1.0) * options.MaxTimingJitterMs) / 1000.0
                : 0.0;
            double actualTimeSec = Math.Max(0.01, ev.TimeSec + jitterSec + (isLate ? 0.185 : 0.0));

            int[] actualMidi = new int[expectedMidi.Length];
            for (int n = 0; n < expectedMidi.Length; n++)
            {
                // Shift by +2 semitones for wrong-note injection.
                actualMidi[n] = isWrong ? expectedMidi[n] + 2 : expectedMidi[n];
            }

            double nextGap = i + 1 < song.Events.Count
                ? Math.Max(0.08, song.Events[i + 1].TimeSec - ev.TimeSec - 0.015)
                : Math.Max(0.25, ev.DurationSec);
            double noteDur = Math.Clamp(Math.Min(Math.Max(ev.DurationSec, 0.16), nextGap), 0.09, 1.5);
            int durSamples = (int)(noteDur * sr);
            int baseStart = (int)Math.Round(actualTimeSec * sr);

            float perStringAmp = ev.IsChord
                ? 0.72f / MathF.Sqrt(ev.Notes.Length)
                : (0.48f + (float)(rng.NextDouble() * 0.16));

            for (int n = 0; n < ev.Notes.Length; n++)
            {
                var note = ev.Notes[n];
                double detune = options.MaxDetuneCents > 0f ? (rng.NextDouble() * 2.0 - 1.0) * options.MaxDetuneCents : 0.0;
                double hz = MusicTheory.MidiToHz(actualMidi[n] + detune / 100.0);

                float bend = note.HasTechnique(Technique.Bend) ? (note.BendSemitones > 0f ? note.BendSemitones : 1f) : 0f;
                float slide = note.HasTechnique(Technique.SlideUp) ? 2f : (note.HasTechnique(Technique.SlideDown) ? -2f : 0f);
                bool vib = note.HasTechnique(Technique.Vibrato);
                float pick = (note.HasTechnique(Technique.HammerOn) || note.HasTechnique(Technique.PullOff)) ? 0.45f : 1.0f;

                int start = baseStart + (ev.IsChord ? n * staggerSamples : 0);
                MixPluckedNote(buffer, start, durSamples, hz, sr, perStringAmp, rng, pick, bend, slide, vib);
            }

            truth.Add(new GroundTruthEvent(i, ev.TimeSec, actualTimeSec, expectedMidi, actualMidi, false, isWrong, isLate));
        }

        ApplyEffects(buffer, options, rng);
        return new RenderedPerformance(buffer, sr, truth);
    }

    private static void ApplyEffects(Span<float> buffer, GuitarRenderOptions options, Random rng)
    {
        // Soft-clipping overdrive (guitar amp simulation)
        if (options.DistortionDrive > 0.01f)
        {
            float drive = 1f + options.DistortionDrive;
            float norm = 1f / MathF.Tanh(drive);
            for (int i = 0; i < buffer.Length; i++)
            {
                buffer[i] = MathF.Tanh(buffer[i] * drive) * norm * 0.85f;
            }
        }

        // Measure signal RMS for SNR-calibrated white noise.
        double sumSq = 0.0;
        for (int i = 0; i < buffer.Length; i++)
        {
            sumSq += buffer[i] * buffer[i];
        }

        float signalRms = buffer.Length > 0 ? MathF.Sqrt((float)(sumSq / buffer.Length)) : 0.1f;
        float noiseAmp = options.NoiseSnrDb < 59f
            ? MathF.Max(0.0005f, signalRms * MathF.Pow(10f, -options.NoiseSnrDb / 20f))
            : 0f;

        for (int i = 0; i < buffer.Length; i++)
        {
            float extra = 0f;
            if (options.Hum50HzAmplitude > 0f)
            {
                double t = i / (double)options.SampleRate;
                extra += options.Hum50HzAmplitude * (float)Math.Sin(2.0 * Math.PI * 50.0 * t);
            }

            if (noiseAmp > 0f)
            {
                extra += (float)((rng.NextDouble() * 2.0 - 1.0) * noiseAmp);
            }

            buffer[i] = Math.Clamp(buffer[i] + extra, -0.99f, 0.99f);
        }
    }
}
