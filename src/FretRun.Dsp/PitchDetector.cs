// SPDX-License-Identifier: GPL-3.0-or-later

namespace FretRun.Dsp;

public readonly record struct PitchEstimate(float Hz, float Confidence);

/// <summary>
/// Allocation-free monophonic pitch detector implementing both YIN (with CMND + parabolic interpolation)
/// and McLeod Pitch Method (MPM / NSDF). Covers guitar range from B1 (61.7 Hz) through E6+ (1450 Hz),
/// resilient to distortion harmonics.
/// </summary>
public sealed class PitchDetector
{
    public const float DefaultMinHz = 56f;   // Below B1 (61.74 Hz)
    public const float DefaultMaxHz = 1480f; // Above F#6 (1480 Hz)

    private readonly float[] _diffBuffer;
    private readonly float[] _cmndBuffer;
    private readonly float[] _nsdfBuffer;

    public PitchDetector(int maxWindowSize = 4096)
    {
        int half = Math.Max(512, maxWindowSize / 2);
        _diffBuffer = new float[half + 2];
        _cmndBuffer = new float[half + 2];
        _nsdfBuffer = new float[half + 2];
    }

    public float YinThreshold { get; set; } = 0.18f;
    public float MpmPeakThreshold { get; set; } = 0.80f;
    public float MinRms { get; set; } = 0.005f;

    /// <summary>
    /// Estimates pitch using YIN with adaptive windowing: uses the full provided buffer (up to 2048/4096)
    /// and validates against MPM on ambiguous or distorted signals.
    /// </summary>
    public PitchEstimate Detect(ReadOnlySpan<float> window, int sampleRate, float minHz = DefaultMinHz, float maxHz = DefaultMaxHz)
    {
        if (window.Length < 256)
        {
            return default;
        }

        float rms = ComputeRms(window);
        if (rms < MinRms)
        {
            return default;
        }

        var yin = DetectYin(window, sampleRate, minHz, maxHz);
        if (yin.Hz > 0f && yin.Confidence >= 0.72f)
        {
            return yin;
        }

        var mpm = DetectMpm(window, sampleRate, minHz, maxHz);
        if (mpm.Hz > 0f && mpm.Confidence > yin.Confidence)
        {
            return mpm;
        }

        return yin;
    }

    /// <summary>
    /// YIN fundamental frequency estimator (de Cheveigné &amp; Kawahara, 2002).
    /// </summary>
    public PitchEstimate DetectYin(ReadOnlySpan<float> window, int sampleRate, float minHz = DefaultMinHz, float maxHz = DefaultMaxHz)
    {
        int n = window.Length;
        int half = n / 2;
        if (half >= _diffBuffer.Length)
        {
            half = _diffBuffer.Length - 2;
        }

        int minTau = Math.Max(2, (int)MathF.Floor(sampleRate / maxHz));
        int maxTau = Math.Min(half - 1, (int)MathF.Ceiling(sampleRate / minHz));
        if (minTau >= maxTau)
        {
            return default;
        }

        int integrationLen = n - maxTau;
        if (integrationLen < 64)
        {
            return default;
        }

        // Step 1 & 2: Difference function d(tau)
        _diffBuffer[0] = 0f;
        for (int tau = 1; tau <= maxTau; tau++)
        {
            double sum = 0.0;
            for (int j = 0; j < integrationLen; j++)
            {
                float delta = window[j] - window[j + tau];
                sum += delta * delta;
            }

            _diffBuffer[tau] = (float)sum;
        }

        // Step 3: Cumulative mean normalized difference d'(tau)
        _cmndBuffer[0] = 1f;
        double runningSum = 0.0;
        for (int tau = 1; tau <= maxTau; tau++)
        {
            runningSum += _diffBuffer[tau];
            _cmndBuffer[tau] = runningSum > 1e-12
                ? (float)(_diffBuffer[tau] * tau / runningSum)
                : 1f;
        }

        // Step 4: Absolute threshold — choose the FIRST dip below threshold to avoid octave-down errors.
        int bestTau = -1;
        for (int tau = minTau; tau <= maxTau; tau++)
        {
            if (_cmndBuffer[tau] < YinThreshold)
            {
                while (tau + 1 <= maxTau && _cmndBuffer[tau + 1] < _cmndBuffer[tau])
                {
                    tau++;
                }

                bestTau = tau;
                break;
            }
        }

        // Fallback: global minimum if no dip crossed the strict threshold (e.g., heavily distorted signal).
        if (bestTau < 0)
        {
            float minVal = float.MaxValue;
            for (int tau = minTau; tau <= maxTau; tau++)
            {
                if (_cmndBuffer[tau] < minVal)
                {
                    minVal = _cmndBuffer[tau];
                    bestTau = tau;
                }
            }

            if (bestTau < 0 || minVal > 0.42f)
            {
                return default;
            }
        }

        // Step 5: Parabolic interpolation for sub-sample frequency precision.
        float refinedTau = ParabolicInterpolate(_cmndBuffer, bestTau, minTau, maxTau);
        float hz = sampleRate / refinedTau;
        float confidence = Math.Clamp(1f - _cmndBuffer[bestTau], 0f, 1f);

        if (hz < minHz || hz > maxHz)
        {
            return default;
        }

        return new PitchEstimate(hz, confidence);
    }

    /// <summary>
    /// McLeod Pitch Method (MPM) using Normalized Square Difference Function (NSDF).
    /// </summary>
    public PitchEstimate DetectMpm(ReadOnlySpan<float> window, int sampleRate, float minHz = DefaultMinHz, float maxHz = DefaultMaxHz)
    {
        int n = window.Length;
        int half = n / 2;
        if (half >= _nsdfBuffer.Length)
        {
            half = _nsdfBuffer.Length - 2;
        }

        int minTau = Math.Max(2, (int)MathF.Floor(sampleRate / maxHz));
        int maxTau = Math.Min(half - 1, (int)MathF.Ceiling(sampleRate / minHz));
        if (minTau >= maxTau)
        {
            return default;
        }

        // Compute NSDF(tau) = 2 * r(tau) / m(tau)
        for (int tau = 0; tau <= maxTau; tau++)
        {
            double acf = 0.0;
            double m = 0.0;
            int len = n - tau;
            for (int j = 0; j < len; j++)
            {
                float a = window[j];
                float b = window[j + tau];
                acf += a * b;
                m += a * a + b * b;
            }

            _nsdfBuffer[tau] = m > 1e-12 ? (float)(2.0 * acf / m) : 0f;
        }

        // Find key maxima (highest peak in each positive lobe after the first negative zero-crossing).
        Span<int> keyPeakTaus = stackalloc int[64];
        Span<float> keyPeakVals = stackalloc float[64];
        int peakCount = 0;
        float overallMax = 0f;

        int pos = 1;
        // Skip initial positive lobe around tau = 0
        while (pos < maxTau && _nsdfBuffer[pos] > 0f)
        {
            pos++;
        }

        while (pos < maxTau && peakCount < keyPeakTaus.Length)
        {
            while (pos < maxTau && _nsdfBuffer[pos] <= 0f)
            {
                pos++;
            }

            int bestIdx = -1;
            float bestVal = float.MinValue;
            while (pos <= maxTau && _nsdfBuffer[pos] > 0f)
            {
                if (_nsdfBuffer[pos] > bestVal)
                {
                    bestVal = _nsdfBuffer[pos];
                    bestIdx = pos;
                }

                pos++;
            }

            if (bestIdx >= minTau && bestIdx <= maxTau && bestVal > 0f)
            {
                keyPeakTaus[peakCount] = bestIdx;
                keyPeakVals[peakCount] = bestVal;
                peakCount++;
                if (bestVal > overallMax)
                {
                    overallMax = bestVal;
                }
            }
        }

        if (peakCount == 0 || overallMax < 0.45f)
        {
            return default;
        }

        float threshold = overallMax * MpmPeakThreshold;
        int chosenTau = -1;
        float chosenVal = 0f;
        for (int i = 0; i < peakCount; i++)
        {
            if (keyPeakVals[i] >= threshold)
            {
                chosenTau = keyPeakTaus[i];
                chosenVal = keyPeakVals[i];
                break;
            }
        }

        if (chosenTau < 0)
        {
            return default;
        }

        float refinedTau = ParabolicInterpolate(_nsdfBuffer, chosenTau, minTau, maxTau);
        float hz = sampleRate / refinedTau;
        if (hz < minHz || hz > maxHz)
        {
            return default;
        }

        return new PitchEstimate(hz, Math.Clamp(chosenVal, 0f, 1f));
    }

    private static float ParabolicInterpolate(float[] array, int index, int minIdx, int maxIdx)
    {
        if (index <= minIdx || index >= maxIdx)
        {
            return index;
        }

        float s0 = array[index - 1];
        float s1 = array[index];
        float s2 = array[index + 1];
        float denom = 2f * (2f * s1 - s2 - s0);
        if (MathF.Abs(denom) < 1e-12f)
        {
            return index;
        }

        float shift = (s2 - s0) / denom;
        shift = Math.Clamp(shift, -0.5f, 0.5f);
        return index + shift;
    }

    private static float ComputeRms(ReadOnlySpan<float> samples)
    {
        double sum = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            sum += samples[i] * samples[i];
        }

        return samples.Length > 0 ? MathF.Sqrt((float)(sum / samples.Length)) : 0f;
    }
}
