// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;

namespace FretRun.Dsp;

public readonly record struct TechniqueResult(
    Technique Technique,
    bool Detected,
    float MetricValue,
    string Description);

/// <summary>
/// Analyzes post-onset pitch trajectories and attack strength to verify guitar techniques:
/// Bend, SlideUp, SlideDown, Vibrato, HammerOn, and PullOff.
/// </summary>
public static class TechniqueAnalyzer
{
    public static TechniqueResult Evaluate(
        Technique expectedTechnique,
        int startMidi,
        ReadOnlySpan<PitchFrame> frames,
        float bendSemitones = 1f,
        float attackStrength = 1f,
        float referencePluckStrength = 1f)
    {
        return expectedTechnique switch
        {
            Technique.Bend => EvaluateBend(startMidi, frames, bendSemitones > 0f ? bendSemitones : 1f),
            Technique.SlideUp => EvaluateSlide(startMidi, frames, ascending: true),
            Technique.SlideDown => EvaluateSlide(startMidi, frames, ascending: false),
            Technique.Vibrato => EvaluateVibrato(startMidi, frames),
            Technique.HammerOn => EvaluateLegato(Technique.HammerOn, attackStrength, referencePluckStrength),
            Technique.PullOff => EvaluateLegato(Technique.PullOff, attackStrength, referencePluckStrength),
            _ => new TechniqueResult(expectedTechnique, true, 0f, "Standard")
        };
    }

    private static TechniqueResult EvaluateBend(int startMidi, ReadOnlySpan<PitchFrame> frames, float targetSemitones)
    {
        if (frames.Length < 3)
        {
            return new TechniqueResult(Technique.Bend, false, 0f, "Insufficient pitch frames");
        }

        double maxDeltaSemitones = 0.0;
        double startMidiEst = double.NaN;

        for (int i = 0; i < frames.Length; i++)
        {
            if (frames[i].Confidence < 0.55f || frames[i].Hz <= 0f)
            {
                continue;
            }

            double m = MusicTheory.HzToMidi(frames[i].Hz);
            if (double.IsNaN(startMidiEst))
            {
                startMidiEst = Math.Abs(m - startMidi) <= 1.2 ? m : startMidi;
            }

            double delta = m - startMidiEst;
            if (delta > maxDeltaSemitones)
            {
                maxDeltaSemitones = delta;
            }
        }

        double required = Math.Max(0.65, targetSemitones * 0.70);
        bool ok = maxDeltaSemitones >= required;
        return new TechniqueResult(
            Technique.Bend,
            ok,
            (float)maxDeltaSemitones,
            ok ? $"Bend +{maxDeltaSemitones:F1} st" : $"Bend too shallow (+{maxDeltaSemitones:F1} st)");
    }

    private static TechniqueResult EvaluateSlide(int startMidi, ReadOnlySpan<PitchFrame> frames, bool ascending)
    {
        double firstMidi = double.NaN;
        double lastMidi = double.NaN;
        int validCount = 0;

        for (int i = 0; i < frames.Length; i++)
        {
            if (frames[i].Confidence < 0.55f || frames[i].Hz <= 0f)
            {
                continue;
            }

            double m = MusicTheory.HzToMidi(frames[i].Hz);
            if (double.IsNaN(firstMidi))
            {
                firstMidi = m;
            }

            lastMidi = m;
            validCount++;
        }

        if (validCount < 3)
        {
            return new TechniqueResult(ascending ? Technique.SlideUp : Technique.SlideDown, false, 0f, "Insufficient frames");
        }

        double delta = lastMidi - firstMidi;
        bool ok = ascending ? delta >= 1.4 : delta <= -1.4;
        return new TechniqueResult(
            ascending ? Technique.SlideUp : Technique.SlideDown,
            ok,
            (float)delta,
            ok ? $"Slide {delta:+0.0;-0.0} st" : $"Slide not detected ({delta:+0.0;-0.0} st)");
    }

    private static TechniqueResult EvaluateVibrato(int centerMidi, ReadOnlySpan<PitchFrame> frames)
    {
        Span<double> cents = stackalloc double[Math.Min(frames.Length, 128)];
        int count = 0;
        double mean = 0.0;

        for (int i = 0; i < frames.Length && count < cents.Length; i++)
        {
            if (frames[i].Confidence < 0.55f || frames[i].Hz <= 0f)
            {
                continue;
            }

            double c = MusicTheory.CentsFromMidi(frames[i].Hz, centerMidi);
            if (Math.Abs(c) > 250.0)
            {
                continue;
            }

            cents[count++] = c;
            mean += c;
        }

        if (count < 6)
        {
            return new TechniqueResult(Technique.Vibrato, false, 0f, "Insufficient frames");
        }

        mean /= count;

        double maxDev = 0.0;
        int zeroCrossings = 0;
        double prev = cents[0] - mean;

        for (int i = 1; i < count; i++)
        {
            double cur = cents[i] - mean;
            double abs = Math.Abs(cur);
            if (abs > maxDev)
            {
                maxDev = abs;
            }

            if ((prev < -4.0 && cur > 4.0) || (prev > 4.0 && cur < -4.0))
            {
                zeroCrossings++;
                prev = cur;
            }
            else if (Math.Abs(cur) > 4.0)
            {
                prev = cur;
            }
        }

        bool ok = zeroCrossings >= 2 && maxDev >= 14.0 && maxDev <= 150.0;
        return new TechniqueResult(
            Technique.Vibrato,
            ok,
            (float)maxDev,
            ok ? $"Vibrato ±{maxDev:F0}c ({zeroCrossings}x)" : $"No vibrato (±{maxDev:F0}c)");
    }

    private static TechniqueResult EvaluateLegato(Technique tech, float attackStrength, float referencePluckStrength)
    {
        float ratio = referencePluckStrength > 1e-4f ? attackStrength / referencePluckStrength : 0.5f;
        // Legato (hammer-on / pull-off) typically exhibits a softer attack transient than a picked note.
        bool ok = ratio <= 0.85f;
        return new TechniqueResult(
            tech,
            ok,
            ratio,
            ok ? $"{tech} clean" : $"{tech} picked hard");
    }
}
