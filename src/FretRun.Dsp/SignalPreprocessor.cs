// SPDX-License-Identifier: GPL-3.0-or-later

namespace FretRun.Dsp;

/// <summary>
/// Allocation-free guitar signal preprocessor:
/// 1) DC blocker, 2) 2nd-order Butterworth high-pass filter (~55 Hz to attenuate mains hum
/// while keeping B1 = 61.74 Hz and E2 = 82.4 Hz intact), 3) RMS and adaptive noise floor estimation.
/// </summary>
public sealed class SignalPreprocessor
{
    private readonly float _b0;
    private readonly float _b1;
    private readonly float _b2;
    private readonly float _a1;
    private readonly float _a2;

    private float _dcPrevX;
    private float _dcPrevY;
    private float _hpZ1;
    private float _hpZ2;
    private float _noiseFloorRms = 0.002f;

    public SignalPreprocessor(int sampleRate = 48000, float highPassHz = 52f)
    {
        // 2nd-order Butterworth high-pass biquad (Direct Form II transposed).
        double w0 = 2.0 * Math.PI * highPassHz / sampleRate;
        double cosW0 = Math.Cos(w0);
        double sinW0 = Math.Sin(w0);
        double alpha = sinW0 / Math.Sqrt(2.0); // Q = 0.7071

        double a0 = 1.0 + alpha;
        _b0 = (float)(((1.0 + cosW0) * 0.5) / a0);
        _b1 = (float)(-(1.0 + cosW0) / a0);
        _b2 = (float)(((1.0 + cosW0) * 0.5) / a0);
        _a1 = (float)((-2.0 * cosW0) / a0);
        _a2 = (float)((1.0 - alpha) / a0);
    }

    public float NoiseFloorRms => _noiseFloorRms;

    public bool EnableNoiseGate { get; set; }

    public float ProcessBuffer(ReadOnlySpan<float> input, Span<float> output)
    {
        int n = Math.Min(input.Length, output.Length);
        double sumSq = 0.0;

        for (int i = 0; i < n; i++)
        {
            float x = input[i];

            // DC blocker: y[n] = x[n] - x[n-1] + 0.995 * y[n-1]
            float dc = x - _dcPrevX + 0.995f * _dcPrevY;
            _dcPrevX = x;
            _dcPrevY = dc;

            // 2nd-order Butterworth HPF
            float y = _b0 * dc + _hpZ1;
            _hpZ1 = _b1 * dc - _a1 * y + _hpZ2;
            _hpZ2 = _b2 * dc - _a2 * y;

            output[i] = y;
            sumSq += y * y;
        }

        float rms = n > 0 ? MathF.Sqrt((float)(sumSq / n)) : 0f;

        // Track slow noise floor during quiet frames.
        if (rms < _noiseFloorRms * 1.5f)
        {
            _noiseFloorRms = 0.98f * _noiseFloorRms + 0.02f * rms;
        }
        else
        {
            _noiseFloorRms = MathF.Min(_noiseFloorRms + 0.00001f, 0.01f);
        }

        if (EnableNoiseGate && rms < MathF.Max(0.004f, _noiseFloorRms * 2.5f))
        {
            output[..n].Clear();
        }

        return rms;
    }

    public static float ComputeRmsDb(float rms) =>
        rms > 1e-6f ? 20f * MathF.Log10(rms) : -120f;

    public void Reset()
    {
        _dcPrevX = 0f;
        _dcPrevY = 0f;
        _hpZ1 = 0f;
        _hpZ2 = 0f;
        _noiseFloorRms = 0.002f;
    }
}
