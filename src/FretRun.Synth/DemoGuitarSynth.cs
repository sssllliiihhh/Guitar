// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;

namespace FretRun.Synth;

/// <summary>
/// Lightweight Karplus-Strong synthetic guitar generator used by FretRun's built-in Demo Mode,
/// letting users preview gameplay, highway scrolling, and real-time DSP scoring without plugging in a guitar.
/// </summary>
public static class DemoGuitarSynth
{
    public static float[] RenderDemoPerformance(Song song, int sampleRate = 48000, double speed = 1.0)
    {
        double clampedSpeed = Math.Clamp(speed, 0.5, 1.0);
        double totalSec = (Math.Max(song.DurationSec, 2.0) / clampedSpeed) + 1.0;
        int totalSamples = (int)Math.Ceiling(totalSec * sampleRate);
        float[] buffer = new float[Math.Max(sampleRate, totalSamples)];
        var rng = new Random(42);
        int staggerSamples = (int)(0.008 * sampleRate);

        for (int i = 0; i < song.Events.Count; i++)
        {
            var ev = song.Events[i];
            double t = ev.TimeSec / clampedSpeed;
            double nextGap = i + 1 < song.Events.Count
                ? Math.Max(0.10, (song.Events[i + 1].TimeSec - ev.TimeSec) / clampedSpeed - 0.015)
                : Math.Max(0.3, ev.DurationSec / clampedSpeed);
            double dur = Math.Clamp(Math.Min(Math.Max(ev.DurationSec / clampedSpeed, 0.18), nextGap), 0.10, 1.4);
            int durSamples = (int)(dur * sampleRate);
            int baseStart = Math.Max(480, (int)Math.Round(t * sampleRate));
            float amp = ev.IsChord ? 0.70f / MathF.Sqrt(ev.Notes.Length) : 0.55f;

            for (int n = 0; n < ev.Notes.Length; n++)
            {
                double hz = MusicTheory.MidiToHz(ev.Notes[n].Midi);
                MixPluck(buffer, baseStart + (ev.IsChord ? n * staggerSamples : 0), durSamples, hz, sampleRate, amp, rng);
            }
        }

        return buffer;
    }

    private static void MixPluck(Span<float> output, int startSample, int durationSamples, double hz, int sr, float amp, Random rng)
    {
        if (hz < 45.0 || hz > 2000.0 || startSample >= output.Length)
        {
            return;
        }

        int len = Math.Min(durationSamples, output.Length - startSample);
        double exactDelay = (sr / hz) + 0.5;
        int intDelay = Math.Max(3, (int)Math.Floor(exactDelay));
        double frac = exactDelay - intDelay;
        if (frac < 0.15)
        {
            intDelay--;
            frac += 1.0;
        }

        double apC = (1.0 - frac) / (1.0 + frac);
        float[] delay = new float[intDelay + 2];
        double prev = 0.0;
        for (int i = 0; i < intDelay; i++)
        {
            prev = 0.85 * (rng.NextDouble() * 2.0 - 1.0) + 0.15 * prev;
            delay[i] = (float)prev;
        }

        double decay = hz < 160.0 ? 0.9985 : (hz < 450.0 ? 0.9972 : 0.9955);
        int idx = 0;
        double apIn = 0.0;
        double apOut = 0.0;
        int attack = Math.Max(8, sr / 600);
        int release = Math.Min(len / 4, sr / 40);

        for (int i = 0; i < len; i++)
        {
            int next = (idx + 1) % intDelay;
            double damped = 0.5 * (delay[idx] + delay[next]) * decay;
            double y = apC * damped + apIn - apC * apOut;
            apIn = damped;
            apOut = y;
            delay[idx] = (float)y;
            idx = next;

            float env = i < attack ? i / (float)attack : (i > len - release && release > 0 ? (len - i) / (float)release : 1f);
            output[startSample + i] = Math.Clamp(output[startSample + i] + (float)(y * amp * env), -0.98f, 0.98f);
        }
    }
}
