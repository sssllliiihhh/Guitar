// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;

namespace FretRun.Synth;

/// <summary>
/// Warm, realistic electric guitar synthesizer used by SongPreviewPlayer and Demo Mode.
/// Models physical guitar acoustics:
/// - Soft-filtered plectrum excitation + pluck-position comb filter (neck/mid pickup position ~22% of scale)
/// - Exact fractional-delay Karplus-Strong string with warm frequency-dependent 3-tap damping
/// - Magnetic humbucker/single-coil pickup RLC resonance (~2.3 kHz warm peak + smooth >4.2 kHz rolloff)
/// - Body wood warmth (~180 Hz) and natural strum velocity/stagger across chord strings.
/// </summary>
public static class DemoGuitarSynth
{
    public static float[] RenderDemoPerformance(
        Song song,
        int sampleRate = 48000,
        double speed = 1.0,
        IReadOnlyList<ChartEvent>? eventsOverride = null)
    {
        var events = eventsOverride ?? song.Events;
        double clampedSpeed = Math.Clamp(speed, 0.5, 1.0);
        double totalSec = (Math.Max(song.DurationSec, 2.0) / clampedSpeed) + 1.2;
        int totalSamples = (int)Math.Ceiling(totalSec * sampleRate);
        float[] buffer = new float[Math.Max(sampleRate, totalSamples)];
        var rng = new Random(42);
        int staggerSamples = (int)(0.0075 * sampleRate); // Crisp 7.5 ms guitar strum stagger

        for (int i = 0; i < events.Count; i++)
        {
            var ev = events[i];
            double t = ev.TimeSec / clampedSpeed;
            double nextGap = i + 1 < events.Count
                ? Math.Max(0.08, (events[i + 1].TimeSec - ev.TimeSec) / clampedSpeed)
                : Math.Max(0.45, ev.DurationSec / clampedSpeed);

            // Let notes ring naturally while muting cleanly just before the next strike so fast riffs and chord changes stay articulate.
            double maxRing = nextGap * (ev.IsChord ? 0.94 : 0.96);
            double desired = Math.Min(ev.DurationSec / clampedSpeed, maxRing);
            double dur = Math.Clamp(Math.Max(desired, Math.Min(0.18, maxRing)), 0.08, 2.2);
            int durSamples = (int)(dur * sampleRate);
            // Ensure event 0 at t=0 starts after one 1024-sample FFT window (21 ms, still Perfect)
            // so the onset detector sees a clean silence -> attack transition.
            int baseStart = Math.Max(1024, (int)Math.Round(t * sampleRate));

            // Keep DI level realistic (~0.36..0.52 peak) so amp/pedals saturate warmly and onset detection stays rock-solid.
            float baseAmp = ev.IsChord ? 0.58f / MathF.Sqrt(ev.Notes.Length) : 0.44f;

            for (int n = 0; n < ev.Notes.Length; n++)
            {
                var note = ev.Notes[n];
                double hz = MusicTheory.MidiToHz(note.Midi);
                // Gently compensate faster cycle decay on higher chord strings so every string in a chord rings evenly.
                float stringBalance = ev.IsChord ? (1.0f + n * 0.04f) : 1.0f;
                float humanVel = 0.96f + (float)(rng.NextDouble() * 0.08);
                bool isPalmMute = note.HasTechnique(Technique.PalmMute);
                bool isLegato = note.HasTechnique(Technique.HammerOn) || note.HasTechnique(Technique.PullOff);

                MixRealisticString(
                    buffer,
                    baseStart + (ev.IsChord ? n * staggerSamples : 0),
                    durSamples,
                    hz,
                    sampleRate,
                    baseAmp * stringBalance * humanVel,
                    isPalmMute,
                    isLegato,
                    rng);
            }
        }

        // Apply magnetic guitar pickup RLC + body warmth filter across the rendered DI track.
        ApplyMagneticPickupFilter(buffer, sampleRate);
        return buffer;
    }

    private static void MixRealisticString(
        Span<float> output,
        int startSample,
        int durationSamples,
        double hz,
        int sr,
        float amp,
        bool palmMute,
        bool legato,
        Random rng)
    {
        if (hz < 45.0 || hz > 2000.0 || startSample >= output.Length)
        {
            return;
        }

        int len = Math.Min(durationSamples, output.Length - startSample);
        if (len <= 32)
        {
            return;
        }

        // Symmetric 3-tap FIR lowpass centered at intDelay has EXACT group delay = intDelay (zero phase skew),
        // provided the ring buffer holds at least intDelay + 2 past samples so x[n - intDelay - 1] is never overwritten.
        // Combining with a first-order Thiran all-pass gives sub-cent pitch accuracy across the entire fretboard.
        double exactDelay = sr / hz;
        int intDelay = Math.Max(4, (int)Math.Floor(exactDelay));
        double frac = exactDelay - intDelay;
        if (frac < 0.2)
        {
            intDelay--;
            frac += 1.0;
        }

        double apC = (1.0 - frac) / (1.0 + frac);
        int bufLen = intDelay + 4;
        float[] delay = new float[bufLen];

        // 1. Warm filtered plectrum excitation (2-pass low-pass removes abrasive white-noise hiss!)
        double lp1 = 0.0;
        double lp2 = 0.0;
        double brightness = palmMute ? 0.22 : (legato ? 0.28 : 0.42);
        float[] exc = new float[intDelay];
        for (int i = 0; i < intDelay; i++)
        {
            double white = rng.NextDouble() * 2.0 - 1.0;
            lp1 += brightness * (white - lp1);
            lp2 += brightness * (lp1 - lp2);
            // Smooth Hann taper at ends of excitation so loop starts seamlessly without a click
            double win = Math.Sin(Math.PI * i / intDelay);
            exc[i] = (float)(lp2 * (0.45 + 0.55 * win));
        }

        // 2. Gentle pickup / pluck position comb filter (~22% of string length — warm guitar character without hollowing fundamentals)
        int pickOffset = Math.Max(1, (int)Math.Round(intDelay * 0.22));
        float[] combed = new float[intDelay];
        float mean = 0f;
        for (int i = 0; i < intDelay; i++)
        {
            int j = (i - pickOffset + intDelay) % intDelay;
            combed[i] = exc[i] - 0.28f * exc[j];
            mean += combed[i];
        }

        mean /= intDelay;
        float peak = 1e-5f;
        for (int i = 0; i < intDelay; i++)
        {
            combed[i] -= mean;
            float a = MathF.Abs(combed[i]);
            if (a > peak) peak = a;
        }

        // Normalize excitation energy and seed the ring buffer (including periodic wrap slots for [n-L-1..n-L+1]).
        float invPeak = 0.90f / peak;
        for (int i = 0; i < bufLen; i++)
        {
            delay[i] = combed[i % intDelay] * invPeak;
        }

        // Frequency-dependent natural string sustain (palm mute damps quickly and warmly).
        double decay = palmMute
            ? 0.988
            : (hz < 160.0 ? 0.9982 : (hz < 350.0 ? 0.9974 : 0.9966));

        // Symmetric 3-tap warm damping (heavier low-pass on each vibration cycle = organic acoustic decay).
        double sideWeight = palmMute ? 0.26 : 0.15;
        double centerWeight = 1.0 - 2.0 * sideWeight;

        int writeIdx = intDelay + 1;
        double apIn = 0.0;
        double apOut = 0.0;
        int attack = Math.Max(16, (int)(sr * (legato ? 0.004 : 0.002))); // Crisp yet smooth 2 ms pick attack
        int release = Math.Min(len / 3, (int)(sr * 0.030));

        for (int i = 0; i < len; i++)
        {
            int idxPrev = writeIdx - intDelay - 1;
            if (idxPrev < 0) idxPrev += bufLen;
            int idxCenter = idxPrev + 1;
            if (idxCenter >= bufLen) idxCenter -= bufLen;
            int idxNext = idxCenter + 1;
            if (idxNext >= bufLen) idxNext -= bufLen;

            double filtered = (sideWeight * delay[idxPrev] + centerWeight * delay[idxCenter] + sideWeight * delay[idxNext]) * decay;
            double y = apC * filtered + apIn - apC * apOut;
            apIn = filtered;
            apOut = y;

            delay[writeIdx] = (float)y;
            writeIdx++;
            if (writeIdx >= bufLen) writeIdx = 0;

            float env = 1f;
            if (i < attack)
            {
                // Smooth raised-cosine attack ramp
                float p = i / (float)attack;
                env = 0.5f * (1f - MathF.Cos(MathF.PI * p));
            }
            else if (i > len - release && release > 0)
            {
                float p = (len - i) / (float)release;
                env = p * p;
            }

            output[startSample + i] += (float)(y * amp * env);
        }
    }

    /// <summary>
    /// Shapes raw string signal with a realistic passive magnetic humbucker/neck-pickup response:
    /// - High-pass 65 Hz (clean sub-bass)
    /// - Body/wood warmth +2.5 dB @ 190 Hz
    /// - Pickup inductance gentle resonance +2.0 dB @ 2.2 kHz
    /// - Smooth 2nd-order rolloff above 3.8 kHz (kills synthetic string buzz).
    /// </summary>
    private static void ApplyMagneticPickupFilter(Span<float> buffer, int sampleRate)
    {
        var hpf = MakeHighPass(sampleRate, 65.0, 0.707);
        var warmth = MakePeaking(sampleRate, 190.0, 1.1, 2.2);
        var pickupPeak = MakePeaking(sampleRate, 2400.0, 1.2, 2.0);
        var lpf1 = MakeLowPass(sampleRate, 4400.0, 0.72);
        var lpf2 = MakeLowPass(sampleRate, 5400.0, 0.707);

        for (int i = 0; i < buffer.Length; i++)
        {
            float x = buffer[i];
            x = hpf.Process(x);
            x = warmth.Process(x);
            x = pickupPeak.Process(x);
            x = lpf1.Process(x);
            x = lpf2.Process(x);
            buffer[i] = Math.Clamp(x, -0.95f, 0.95f);
        }
    }

    private struct SimpleBiquad
    {
        public float B0, B1, B2, A1, A2, Z1, Z2;

        public float Process(float x)
        {
            float y = B0 * x + Z1;
            Z1 = B1 * x - A1 * y + Z2;
            Z2 = B2 * x - A2 * y;
            return y;
        }
    }

    private static SimpleBiquad MakeLowPass(double sr, double f, double q)
    {
        double w0 = 2.0 * Math.PI * Math.Clamp(f, 20, sr * 0.45) / sr;
        double cos = Math.Cos(w0), alpha = Math.Sin(w0) / (2.0 * q), a0 = 1.0 + alpha;
        return new SimpleBiquad
        {
            B0 = (float)(((1.0 - cos) * 0.5) / a0),
            B1 = (float)((1.0 - cos) / a0),
            B2 = (float)(((1.0 - cos) * 0.5) / a0),
            A1 = (float)((-2.0 * cos) / a0),
            A2 = (float)((1.0 - alpha) / a0)
        };
    }

    private static SimpleBiquad MakeHighPass(double sr, double f, double q)
    {
        double w0 = 2.0 * Math.PI * Math.Clamp(f, 20, sr * 0.45) / sr;
        double cos = Math.Cos(w0), alpha = Math.Sin(w0) / (2.0 * q), a0 = 1.0 + alpha;
        return new SimpleBiquad
        {
            B0 = (float)(((1.0 + cos) * 0.5) / a0),
            B1 = (float)(-(1.0 + cos) / a0),
            B2 = (float)(((1.0 + cos) * 0.5) / a0),
            A1 = (float)((-2.0 * cos) / a0),
            A2 = (float)((1.0 - alpha) / a0)
        };
    }

    private static SimpleBiquad MakePeaking(double sr, double f, double q, double gainDb)
    {
        double a = Math.Pow(10.0, gainDb / 40.0);
        double w0 = 2.0 * Math.PI * Math.Clamp(f, 20, sr * 0.45) / sr;
        double cos = Math.Cos(w0), alpha = Math.Sin(w0) / (2.0 * q), a0 = 1.0 + alpha / a;
        return new SimpleBiquad
        {
            B0 = (float)((1.0 + alpha * a) / a0),
            B1 = (float)((-2.0 * cos) / a0),
            B2 = (float)((1.0 - alpha * a) / a0),
            A1 = (float)((-2.0 * cos) / a0),
            A2 = (float)((1.0 - alpha / a) / a0)
        };
    }
}
