// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;

namespace FretRun.Dsp;

/// <summary>
/// Allocation-free biquad IIR filter (Direct Form II Transposed) used in tone stacks,
/// pedal pre-emphasis filters, anti-aliasing filters, and speaker cabinet resonance shaping.
/// </summary>
internal struct BiquadFilter
{
    private float _b0, _b1, _b2, _a1, _a2;
    private float _z1, _z2;

    public void SetLowPass(double sampleRate, double freqHz, double q = 0.7071)
    {
        double w0 = 2.0 * Math.PI * Math.Clamp(freqHz, 20.0, sampleRate * 0.45) / sampleRate;
        double cos = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2.0 * Math.Max(0.1, q));
        double a0 = 1.0 + alpha;
        _b0 = (float)(((1.0 - cos) * 0.5) / a0);
        _b1 = (float)((1.0 - cos) / a0);
        _b2 = _b0;
        _a1 = (float)((-2.0 * cos) / a0);
        _a2 = (float)((1.0 - alpha) / a0);
    }

    public void SetHighPass(double sampleRate, double freqHz, double q = 0.7071)
    {
        double w0 = 2.0 * Math.PI * Math.Clamp(freqHz, 20.0, sampleRate * 0.45) / sampleRate;
        double cos = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2.0 * Math.Max(0.1, q));
        double a0 = 1.0 + alpha;
        _b0 = (float)(((1.0 + cos) * 0.5) / a0);
        _b1 = (float)(-(1.0 + cos) / a0);
        _b2 = _b0;
        _a1 = (float)((-2.0 * cos) / a0);
        _a2 = (float)((1.0 - alpha) / a0);
    }

    public void SetPeaking(double sampleRate, double freqHz, double q, double gainDb)
    {
        double a = Math.Pow(10.0, gainDb / 40.0);
        double w0 = 2.0 * Math.PI * Math.Clamp(freqHz, 20.0, sampleRate * 0.45) / sampleRate;
        double cos = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2.0 * Math.Max(0.1, q));
        double a0 = 1.0 + alpha / a;
        _b0 = (float)((1.0 + alpha * a) / a0);
        _b1 = (float)((-2.0 * cos) / a0);
        _b2 = (float)((1.0 - alpha * a) / a0);
        _a1 = (float)((-2.0 * cos) / a0);
        _a2 = (float)((1.0 - alpha / a) / a0);
    }

    public void SetLowShelf(double sampleRate, double freqHz, double gainDb)
    {
        double a = Math.Pow(10.0, gainDb / 40.0);
        double w0 = 2.0 * Math.PI * Math.Clamp(freqHz, 20.0, sampleRate * 0.45) / sampleRate;
        double cos = Math.Cos(w0);
        double alpha = Math.Sin(w0) * 0.5 * Math.Sqrt(2.0);
        double sqrtA2Alpha = 2.0 * Math.Sqrt(a) * alpha;
        double a0 = (a + 1.0) + (a - 1.0) * cos + sqrtA2Alpha;
        _b0 = (float)((a * ((a + 1.0) - (a - 1.0) * cos + sqrtA2Alpha)) / a0);
        _b1 = (float)((2.0 * a * ((a - 1.0) - (a + 1.0) * cos)) / a0);
        _b2 = (float)((a * ((a + 1.0) - (a - 1.0) * cos - sqrtA2Alpha)) / a0);
        _a1 = (float)((-2.0 * ((a - 1.0) + (a + 1.0) * cos)) / a0);
        _a2 = (float)(((a + 1.0) + (a - 1.0) * cos - sqrtA2Alpha) / a0);
    }

    public void SetHighShelf(double sampleRate, double freqHz, double gainDb)
    {
        double a = Math.Pow(10.0, gainDb / 40.0);
        double w0 = 2.0 * Math.PI * Math.Clamp(freqHz, 20.0, sampleRate * 0.45) / sampleRate;
        double cos = Math.Cos(w0);
        double alpha = Math.Sin(w0) * 0.5 * Math.Sqrt(2.0);
        double sqrtA2Alpha = 2.0 * Math.Sqrt(a) * alpha;
        double a0 = (a + 1.0) - (a - 1.0) * cos + sqrtA2Alpha;
        _b0 = (float)((a * ((a + 1.0) + (a - 1.0) * cos + sqrtA2Alpha)) / a0);
        _b1 = (float)((-2.0 * a * ((a - 1.0) + (a + 1.0) * cos)) / a0);
        _b2 = (float)((a * ((a + 1.0) + (a - 1.0) * cos - sqrtA2Alpha)) / a0);
        _a1 = (float)((2.0 * ((a - 1.0) - (a + 1.0) * cos)) / a0);
        _a2 = (float)(((a + 1.0) - (a - 1.0) * cos - sqrtA2Alpha) / a0);
    }

    public float Process(float x)
    {
        float y = _b0 * x + _z1;
        _z1 = _b1 * x - _a1 * y + _z2;
        _z2 = _b2 * x - _a2 * y;
        return y;
    }

    public void Reset()
    {
        _z1 = 0f;
        _z2 = 0f;
    }
}

/// <summary>
/// Real-time, zero-allocation electric guitar rig emulator with 2x oversampled tube/pedal nonlinearity:
/// Noise Gate -> Compressor -> [2x Oversampled: Drive/Fuzz Pedal -> Multi-stage Soft-Knee Tube Amp Head with inter-stage Miller LPF]
/// -> 3-Band Tone Stack + Presence -> Cabinet Speaker Simulator (FIR IR + smooth 3-pole Butterworth rolloff &amp; ice-pick tamer)
/// -> Stereo Chorus/Phaser -> Warm Analog Ping-Pong Delay -> Warm Damped Reverb -> Soft Limiter.
///
/// Safe to invoke directly inside real-time audio callbacks (IAudioProcessor.Process).
/// </summary>
public sealed class GuitarAmpEngine
{
    private const int MaxIrTaps = 128;
    private const int IrMask = MaxIrTaps - 1;
    private const int MaxDelaySamples = 96000;
    private const int MaxModSamples = 4096;

    private readonly int _sampleRate;
    private readonly int _osRate; // 2x oversampled rate for nonlinear stages (eliminates aliasing fizz!)
    private volatile GuitarTonePreset _preset = TonePresetLibrary.CleanSparkle;
    private int _presetVersion;
    private int _appliedVersion = -1;

    // Gate & Compressor state
    private float _gateEnv;
    private float _gateGain = 1f;
    private float _compEnv;

    // 2x Oversampling anti-aliasing filters (operating at _osRate)
    private float _osPrevIn;
    private BiquadFilter _osUpLpf;
    private BiquadFilter _osDownLpf;

    // Pedal & inter-stage tube filters (operating at _osRate)
    private BiquadFilter _pedalPreHpf;
    private BiquadFilter _pedalMidHump;
    private BiquadFilter _pedalToneLpf;
    private BiquadFilter _ampInputHpf;
    private BiquadFilter _ampPreClipLpf;
    private BiquadFilter _ampInterStageLpf;
    private float _tubeSagEnv;
    private float _dcPrevX;
    private float _dcPrevY;

    // Amp tone stack (operating at _sampleRate)
    private BiquadFilter _ampBass;
    private BiquadFilter _ampMid;
    private BiquadFilter _ampTreble;
    private BiquadFilter _ampPresence;

    // Cabinet simulator: FIR convolution + smooth cascaded speaker filters (no shrill ringing!)
    private readonly float[] _irCoeffs = new float[MaxIrTaps];
    private readonly float[] _irRing = new float[MaxIrTaps];
    private int _irLength = 48;
    private int _irWritePos;
    private BiquadFilter _cabHpf;
    private BiquadFilter _cabResonance;
    private BiquadFilter _cabNotch;
    private BiquadFilter _cabPresence;
    private BiquadFilter _cabFizzTamer;
    private BiquadFilter _cabLpf1;
    private BiquadFilter _cabLpf2;
    private BiquadFilter _cabLpf3;

    // Modulation (Stereo Chorus / Phaser)
    private readonly float[] _modDelay = new float[MaxModSamples];
    private int _modWritePos;
    private double _modPhase;
    private float _phaserAp1, _phaserAp2, _phaserAp3, _phaserAp4;

    // Stereo Ping-Pong Analog Delay
    private readonly float[] _delayL = new float[MaxDelaySamples];
    private readonly float[] _delayR = new float[MaxDelaySamples];
    private int _delayWritePos;
    private float _delayFbLpL;
    private float _delayFbLpR;

    // Stereo Freeverb Reverb (warmly damped comb + allpass filters)
    private readonly float[][] _combBufL;
    private readonly float[][] _combBufR;
    private readonly int[] _combPosL = new int[4];
    private readonly int[] _combPosR = new int[4];
    private readonly float[] _combFilterL = new float[4];
    private readonly float[] _combFilterR = new float[4];
    private readonly float[][] _apBufL;
    private readonly float[][] _apBufR;
    private readonly int[] _apPosL = new int[2];
    private readonly int[] _apPosR = new int[2];

    // Optional reference tone generator for Guided Tuner
    private volatile float _refToneHz;
    private volatile float _refToneGain;
    private double _refTonePhase;

    public GuitarAmpEngine(int sampleRate = 48000)
    {
        _sampleRate = sampleRate > 0 ? sampleRate : 48000;
        _osRate = _sampleRate * 2;
        double scale = _sampleRate / 44100.0;

        int[] combLensL = [(int)(1116 * scale), (int)(1188 * scale), (int)(1277 * scale), (int)(1356 * scale)];
        int[] combLensR = [(int)(1139 * scale), (int)(1211 * scale), (int)(1300 * scale), (int)(1379 * scale)];
        int[] apLensL = [(int)(225 * scale), (int)(556 * scale)];
        int[] apLensR = [(int)(248 * scale), (int)(579 * scale)];

        _combBufL = new float[4][];
        _combBufR = new float[4][];
        for (int i = 0; i < 4; i++)
        {
            _combBufL[i] = new float[Math.Max(64, combLensL[i])];
            _combBufR[i] = new float[Math.Max(64, combLensR[i])];
        }

        _apBufL = new float[2][];
        _apBufR = new float[2][];
        for (int i = 0; i < 2; i++)
        {
            _apBufL[i] = new float[Math.Max(32, apLensL[i])];
            _apBufR[i] = new float[Math.Max(32, apLensR[i])];
        }

        _osUpLpf.SetLowPass(_osRate, _sampleRate * 0.40, 0.7071);
        _osDownLpf.SetLowPass(_osRate, _sampleRate * 0.38, 0.7071);

        SetPreset(TonePresetLibrary.CleanSparkle);
    }

    public bool MonitoringEnabled { get; set; } = true;
    public float MonitorVolume { get; set; } = 0.85f;
    public GuitarTonePreset CurrentPreset => _preset;

    public void SetPreset(GuitarTonePreset preset)
    {
        _preset = preset ?? TonePresetLibrary.CleanSparkle;
        Interlocked.Increment(ref _presetVersion);
    }

    public void SetReferenceTone(float hz, float gain = 0.22f)
    {
        _refToneHz = hz;
        _refToneGain = hz > 20f ? Math.Clamp(gain, 0f, 0.5f) : 0f;
    }

    public void LoadCustomIr(ReadOnlySpan<float> irSamples)
    {
        int len = Math.Clamp(irSamples.Length, 1, MaxIrTaps);
        double energy = 0.0;
        for (int i = 0; i < len; i++)
        {
            energy += irSamples[i] * irSamples[i];
        }

        float norm = energy > 1e-8 ? (float)(1.0 / Math.Sqrt(energy)) : 1f;
        for (int i = 0; i < len; i++)
        {
            _irCoeffs[i] = irSamples[i] * norm;
        }

        for (int i = len; i < MaxIrTaps; i++)
        {
            _irCoeffs[i] = 0f;
        }

        _irLength = len;
    }

    /// <summary>
    /// Processes mono DI guitar input and mixes stereo wet amp+cabinet+FX signal into <paramref name="stereoOutput"/>.
    /// Strictly RT-safe: zero allocations, zero locks.
    /// </summary>
    public void ProcessAndMixStereo(ReadOnlySpan<float> monoInput, Span<float> stereoOutput)
    {
        int frames = Math.Min(monoInput.Length, stereoOutput.Length / 2);

        float refHz = _refToneHz;
        float refGain = _refToneGain;
        if (refHz > 20f && refGain > 0.0005f)
        {
            double phaseStep = 2.0 * Math.PI * refHz / _sampleRate;
            for (int i = 0; i < frames; i++)
            {
                float s = (float)(Math.Sin(_refTonePhase) * 0.78
                    + Math.Sin(_refTonePhase * 2.0) * 0.16
                    + Math.Sin(_refTonePhase * 3.0) * 0.06) * refGain;
                _refTonePhase += phaseStep;
                if (_refTonePhase > 2.0 * Math.PI)
                {
                    _refTonePhase -= 2.0 * Math.PI;
                }

                stereoOutput[i * 2] += s;
                stereoOutput[i * 2 + 1] += s;
            }
        }

        if (!MonitoringEnabled || MonitorVolume <= 0.001f)
        {
            return;
        }

        var preset = _preset;
        int ver = Volatile.Read(ref _presetVersion);
        if (ver != _appliedVersion)
        {
            ConfigureFiltersForPreset(preset);
            _appliedVersion = ver;
        }

        float gateThresh = MathF.Pow(10f, preset.GateThresholdDb / 20f);
        float outScale = preset.OutputGain * MonitorVolume;
        int delaySamplesL = Math.Clamp((int)(_sampleRate * (preset.DelayTimeMs / 1000.0)), 64, MaxDelaySamples - 2);
        int delaySamplesR = Math.Clamp((int)(delaySamplesL * 0.75f), 64, MaxDelaySamples - 2);
        double modPhaseInc = 2.0 * Math.PI * Math.Clamp(preset.ModRateHz, 0.1f, 8f) / _sampleRate;
        float reverbFb = Math.Clamp(0.64f + preset.ReverbRoomSize * 0.26f, 0.58f, 0.90f);

        for (int i = 0; i < frames; i++)
        {
            float x = monoInput[i];

            // 1. Noise Gate
            if (preset.GateEnabled)
            {
                float absX = MathF.Abs(x);
                _gateEnv = absX > _gateEnv ? (0.85f * _gateEnv + 0.15f * absX) : (0.9992f * _gateEnv + 0.0008f * absX);
                float targetGain = _gateEnv >= gateThresh ? 1f : (_gateEnv >= gateThresh * 0.5f ? (_gateEnv / gateThresh) : 0f);
                float coeff = targetGain > _gateGain ? 0.08f : 0.003f;
                _gateGain += (targetGain - _gateGain) * coeff;
                x *= _gateGain;
            }

            // 2. Optical Compressor Pedal
            if (preset.CompEnabled && preset.CompAmount > 0.01f)
            {
                float absX = MathF.Abs(x);
                _compEnv = absX > _compEnv ? (0.96f * _compEnv + 0.04f * absX) : (0.9995f * _compEnv + 0.0005f * absX);
                float thresh = 0.09f;
                if (_compEnv > thresh)
                {
                    float over = _compEnv / thresh;
                    float ratio = 1f + preset.CompAmount * 4.5f;
                    x *= MathF.Pow(over, (1f / ratio) - 1f);
                }

                x *= 1f + preset.CompAmount * 0.75f;
            }

            // 3 & 4. 2x Oversampled Drive Pedal + Multi-stage Soft-Knee Tube Amp Head
            //        (2x linear interpolation -> anti-alias LPF -> nonlinear stages -> anti-alias LPF -> downsample)
            float midSample = 0.5f * (_osPrevIn + x);
            _osPrevIn = x;

            float os0 = ProcessNonlinearStage(_osUpLpf.Process(midSample), preset);
            float os1 = ProcessNonlinearStage(_osUpLpf.Process(x), preset);
            _ = _osDownLpf.Process(os0);
            float ampOut = _osDownLpf.Process(os1);

            // 4b. Amp 3-Band Tone Stack + Presence (at base sample rate)
            float eq = _ampBass.Process(ampOut);
            eq = _ampMid.Process(eq);
            eq = _ampTreble.Process(eq);
            eq = _ampPresence.Process(eq);

            // 5. Speaker Cabinet Simulator (FIR IR + warm wood thump + smooth 3-pole rolloff)
            if (preset.Cabinet != CabinetModel.Bypass)
            {
                eq = ProcessCabinet(eq);
            }

            // 6. Stereo Modulation (Chorus / Phaser)
            float left = eq;
            float right = eq;
            if (preset.Modulation == ModulationType.Chorus && preset.ModMix > 0.005f)
            {
                ProcessChorus(eq, preset, modPhaseInc, out left, out right);
            }
            else if (preset.Modulation == ModulationType.Phaser && preset.ModMix > 0.005f)
            {
                ProcessPhaser(eq, preset, modPhaseInc, out left, out right);
            }

            // 7. Warm Analog Ping-Pong Delay
            if (preset.DelayEnabled && preset.DelayMix > 0.005f)
            {
                int readL = (_delayWritePos - delaySamplesL + MaxDelaySamples) % MaxDelaySamples;
                int readR = (_delayWritePos - delaySamplesR + MaxDelaySamples) % MaxDelaySamples;
                float tapL = _delayL[readL];
                float tapR = _delayR[readR];

                // Darker analog bucket-brigade feedback low-pass
                _delayFbLpL = 0.78f * _delayFbLpL + 0.22f * tapR;
                _delayFbLpR = 0.78f * _delayFbLpR + 0.22f * tapL;

                float fb = Math.Clamp(preset.DelayFeedback, 0f, 0.76f);
                _delayL[_delayWritePos] = left + _delayFbLpL * fb;
                _delayR[_delayWritePos] = right + _delayFbLpR * fb;
                _delayWritePos = (_delayWritePos + 1) % MaxDelaySamples;

                left += tapL * preset.DelayMix;
                right += tapR * preset.DelayMix;
            }

            // 8. Warm Damped Stereo Reverb
            if (preset.ReverbEnabled && preset.ReverbMix > 0.005f)
            {
                ProcessReverb(left, right, reverbFb, preset.ReverbMix, out left, out right);
            }

            // 9. Master Output + Transparent Soft-Knee Safety Limiter
            float outL = SoftTubeClip(left * outScale * 1.05f) * 0.90f;
            float outR = SoftTubeClip(right * outScale * 1.05f) * 0.90f;

            stereoOutput[i * 2] = Math.Clamp(stereoOutput[i * 2] + outL, -0.96f, 0.96f);
            stereoOutput[i * 2 + 1] = Math.Clamp(stereoOutput[i * 2 + 1] + outR, -0.96f, 0.96f);
        }
    }

    // Runs at 2x oversampled rate (_osRate) for alias-free, smooth analog overdrive & distortion.
    private float ProcessNonlinearStage(float x, GuitarTonePreset p)
    {
        if (p.Pedal != PedalType.None)
        {
            x = ProcessDrivePedal(x, p);
        }

        return ProcessAmpHead(x, p);
    }

    private float ProcessDrivePedal(float x, GuitarTonePreset p)
    {
        float drive = Math.Clamp(p.PedalDrive, 0f, 1f);
        float level = Math.Clamp(p.PedalLevel, 0.1f, 1.5f);

        switch (p.Pedal)
        {
            case PedalType.CleanBoost:
                return SoftTubeClip(x * (1f + drive * 1.8f)) * level;

            case PedalType.TubeScreamer:
                // Classic warm TS808 soft diode clipping with 720 Hz mid focus + clean blend
                float pre = _pedalMidHump.Process(_pedalPreHpf.Process(x));
                float driven = SoftTubeClip(pre * (1.8f + drive * 6.5f));
                float mixed = driven * 0.78f + pre * 0.22f;
                return _pedalToneLpf.Process(mixed) * level;

            case PedalType.RatDistortion:
                // Warm-edged op-amp grunge distortion (asymmetric soft-hard knee, no digital buzz)
                float ratPre = _pedalPreHpf.Process(x) * (2.4f + drive * 11.0f);
                float clipped = MathF.Atan(ratPre * 1.15f + 0.08f) * 0.6366f - 0.05f;
                return _pedalToneLpf.Process(clipped) * level * 0.88f;

            case PedalType.BigMuffFuzz:
                // Thick, wooly dual-stage transistor fuzz with smooth top-end rolloff
                float s1 = SoftTubeClip(x * (2.8f + drive * 10.0f) + 0.06f) - 0.058f;
                float s2 = SoftTubeClip(s1 * (2.0f + drive * 5.0f) - 0.05f) + 0.048f;
                return _pedalToneLpf.Process(s2) * level * 0.82f;

            default:
                return x;
        }
    }

    private float ProcessAmpHead(float x, GuitarTonePreset p)
    {
        float g = Math.Clamp(p.AmpGain, 0f, 1f);
        x = _ampInputHpf.Process(x);
        x = _ampPreClipLpf.Process(x);

        // Subtle tube power-supply sag (softens harsh pick transients into warm bloom)
        float absX = MathF.Abs(x);
        _tubeSagEnv = absX > _tubeSagEnv ? (0.985f * _tubeSagEnv + 0.015f * absX) : (0.9996f * _tubeSagEnv + 0.0004f * absX);
        float sag = 1f / (1f + _tubeSagEnv * 0.55f);
        x *= sag;

        switch (p.Amp)
        {
            case AmpModel.CleanTwin:
                x = SoftTubeClip(x * (1.15f + g * 1.8f));
                break;

            case AmpModel.AcousticPreamp:
                x = SoftTubeClip(x * (1.05f + g * 0.9f));
                break;

            case AmpModel.BluesTweed:
                // Warm 12AX7 asymmetric triode saturation (rich musical 2nd harmonic)
                float t1 = SoftTubeClip((x * (1.6f + g * 5.2f)) + 0.11f) - 0.109f;
                t1 = _ampInterStageLpf.Process(t1);
                x = SoftTubeClip(t1 * (1.15f + g * 1.8f));
                break;

            case AmpModel.BritishCrunch:
                // Classic Plexi / JCM800 two-stage tube preamp with inter-stage smoothing
                float b1 = SoftTubeClip((x * (2.0f + g * 8.0f)) + 0.09f) - 0.089f;
                b1 = _ampInterStageLpf.Process(b1);
                float b2 = SoftTubeClip((b1 * (1.6f + g * 3.8f)) - 0.07f) + 0.069f;
                x = b2 * 0.88f;
                break;

            case AmpModel.ModernHighGain:
                // Liquid 3-stage high-gain preamp with Miller-capacitance smoothing between stages
                float m1 = SoftTubeClip((x * (2.6f + g * 11.0f)) + 0.12f) - 0.118f;
                m1 = _ampInterStageLpf.Process(m1);
                float m2 = SoftTubeClip((m1 * (1.9f + g * 5.2f)) - 0.09f) + 0.089f;
                float m3 = MathF.Atan(m2 * (1.4f + g * 2.4f)) * 0.6366f;
                x = m3 * 0.84f;
                break;
        }

        // Remove DC offset introduced by asymmetric tube bias.
        float dc = x - _dcPrevX + 0.997f * _dcPrevY;
        _dcPrevX = x;
        _dcPrevY = dc;
        return dc;
    }

    /// <summary>
    /// Smooth soft-knee algebraic tube waveshaper: x / sqrt(1 + x^2).
    /// Produces rounder, warmer harmonic saturation than hard tanh/clipping.
    /// </summary>
    private static float SoftTubeClip(float x) => x / MathF.Sqrt(1f + x * x);

    private float ProcessCabinet(float x)
    {
        // 1. Short FIR Impulse Response convolution (captures mic placement & cabinet early reflections)
        int writePos = _irWritePos & IrMask;
        _irRing[writePos] = x;
        float acc = 0f;
        int idx = writePos;
        int len = Math.Min(_irLength, MaxIrTaps);
        for (int k = 0; k < len; k++)
        {
            acc += _irRing[idx] * _irCoeffs[k];
            idx = (idx - 1) & IrMask;
        }

        _irWritePos = (writePos + 1) & IrMask;

        // 2. Warm wooden cab resonance, midrange voicing, 4 kHz fizz tamer, and smooth 3-pole Butterworth speaker rolloff
        float y = _cabHpf.Process(acc);
        y = _cabResonance.Process(y);
        y = _cabNotch.Process(y);
        y = _cabPresence.Process(y);
        y = _cabFizzTamer.Process(y);
        y = _cabLpf1.Process(y);
        y = _cabLpf2.Process(y);
        y = _cabLpf3.Process(y);
        return y;
    }

    private void ProcessChorus(float x, GuitarTonePreset p, double phaseInc, out float left, out float right)
    {
        _modDelay[_modWritePos] = x;

        float lfoL = MathF.Sin((float)_modPhase);
        float lfoR = MathF.Cos((float)_modPhase);
        _modPhase += phaseInc;
        if (_modPhase > 2.0 * Math.PI) _modPhase -= 2.0 * Math.PI;

        float baseDelay = _sampleRate * 0.015f;
        float sweep = _sampleRate * 0.0055f * p.ModDepth;

        float wetL = ReadModDelay(baseDelay + lfoL * sweep);
        float wetR = ReadModDelay(baseDelay + lfoR * sweep);

        _modWritePos = (_modWritePos + 1) % MaxModSamples;

        float mix = Math.Clamp(p.ModMix, 0f, 0.8f);
        left = x * (1f - mix * 0.5f) + wetL * mix;
        right = x * (1f - mix * 0.5f) + wetR * mix;
    }

    private float ReadModDelay(float delaySamples)
    {
        float readPos = _modWritePos - delaySamples;
        while (readPos < 0) readPos += MaxModSamples;
        int i0 = (int)readPos % MaxModSamples;
        int i1 = (i0 + 1) % MaxModSamples;
        float frac = readPos - MathF.Floor(readPos);
        return _modDelay[i0] * (1f - frac) + _modDelay[i1] * frac;
    }

    private void ProcessPhaser(float x, GuitarTonePreset p, double phaseInc, out float left, out float right)
    {
        float lfo = 0.5f * (1f + MathF.Sin((float)_modPhase));
        _modPhase += phaseInc;
        if (_modPhase > 2.0 * Math.PI) _modPhase -= 2.0 * Math.PI;

        float minF = 240f;
        float maxF = 1500f * (0.4f + 0.6f * p.ModDepth);
        float f = minF + (maxF - minF) * lfo;
        float a = (1f - MathF.Tan(MathF.PI * f / _sampleRate)) / (1f + MathF.Tan(MathF.PI * f / _sampleRate));
        a = Math.Clamp(a, -0.95f, 0.95f);

        float y = AllPass1(x, a, ref _phaserAp1);
        y = AllPass1(y, a, ref _phaserAp2);
        y = AllPass1(y, a, ref _phaserAp3);
        y = AllPass1(y, a, ref _phaserAp4);

        float mix = Math.Clamp(p.ModMix, 0f, 0.75f);
        left = x * (1f - mix * 0.5f) + y * mix;
        right = x * (1f - mix * 0.5f) - y * mix * 0.7f;
    }

    private static float AllPass1(float x, float a, ref float state)
    {
        float y = -a * x + state;
        state = x + a * y;
        return y;
    }

    private void ProcessReverb(float inL, float inR, float fb, float wetMix, out float outL, out float outR)
    {
        float mono = (inL + inR) * 0.25f;
        float sumL = 0f;
        float sumR = 0f;
        const float damp = 0.52f; // Warmly damped reverb tail (never metallic!)

        for (int c = 0; c < 4; c++)
        {
            float[] bL = _combBufL[c];
            int pL = _combPosL[c];
            float yL = bL[pL];
            _combFilterL[c] = yL * (1f - damp) + _combFilterL[c] * damp;
            bL[pL] = mono + _combFilterL[c] * fb;
            _combPosL[c] = (pL + 1) % bL.Length;
            sumL += yL;

            float[] bR = _combBufR[c];
            int pR = _combPosR[c];
            float yR = bR[pR];
            _combFilterR[c] = yR * (1f - damp) + _combFilterR[c] * damp;
            bR[pR] = mono + _combFilterR[c] * fb;
            _combPosR[c] = (pR + 1) % bR.Length;
            sumR += yR;
        }

        for (int a = 0; a < 2; a++)
        {
            sumL = ReverbAllPass(_apBufL[a], ref _apPosL[a], sumL);
            sumR = ReverbAllPass(_apBufR[a], ref _apPosR[a], sumR);
        }

        float wet = Math.Clamp(wetMix, 0f, 0.85f);
        outL = inL * (1f - wet * 0.35f) + sumL * wet;
        outR = inR * (1f - wet * 0.35f) + sumR * wet;
    }

    private static float ReverbAllPass(float[] buf, ref int pos, float input)
    {
        float delayed = buf[pos];
        float output = -input + delayed;
        buf[pos] = input + delayed * 0.5f;
        pos = (pos + 1) % buf.Length;
        return output;
    }

    private void ConfigureFiltersForPreset(GuitarTonePreset p)
    {
        // Pedal & pre-clip filters run at 2x oversampled rate (_osRate)
        _pedalPreHpf.SetHighPass(_osRate, p.Pedal == PedalType.TubeScreamer ? 260.0 : 85.0);
        _pedalMidHump.SetPeaking(_osRate, 720.0, 1.0, p.Pedal == PedalType.TubeScreamer ? 4.8 : 0.0);
        double pedalCutoff = 1300.0 + Math.Clamp(p.PedalTone, 0f, 1f) * 3400.0;
        _pedalToneLpf.SetLowPass(_osRate, pedalCutoff, 0.707);

        _ampInputHpf.SetHighPass(_osRate, p.Amp == AmpModel.ModernHighGain ? 110.0 : 65.0);
        // Gentle pre-clip & inter-stage Miller capacitance rolloff eliminates harsh digital distortion fizz!
        _ampPreClipLpf.SetLowPass(_osRate, p.Amp == AmpModel.AcousticPreamp ? 8500.0 : 5200.0, 0.707);
        _ampInterStageLpf.SetLowPass(_osRate, p.Amp == AmpModel.ModernHighGain ? 4400.0 : 5000.0, 0.707);

        // Musical 3-band EQ + Presence (-8 dB .. +8 dB around 0.5 neutral)
        _ampBass.SetLowShelf(_sampleRate, 115.0, (p.Bass - 0.5) * 14.0);
        _ampMid.SetPeaking(_sampleRate, p.Amp == AmpModel.ModernHighGain ? 620.0 : 760.0, 0.95, (p.Mid - 0.5) * 12.0);
        _ampTreble.SetHighShelf(_sampleRate, 2400.0, (p.Treble - 0.5) * 11.0);
        _ampPresence.SetPeaking(_sampleRate, 3600.0, 1.0, (p.Presence - 0.5) * 8.0);

        ConfigureCabinet(p.Cabinet);
    }

    private void ConfigureCabinet(CabinetModel cab)
    {
        // Smooth early-reflection FIR + warm natural speaker cone voicing (no spiky resonances!)
        _irLength = 48;
        Array.Clear(_irCoeffs);
        _irCoeffs[0] = 0.76f;

        switch (cab)
        {
            case CabinetModel.Cab1x12Combo:
                _irCoeffs[3] = 0.22f;
                _irCoeffs[8] = -0.10f;
                _irCoeffs[17] = 0.08f;
                _irCoeffs[29] = -0.04f;
                _cabHpf.SetHighPass(_sampleRate, 80.0, 0.707);
                _cabResonance.SetPeaking(_sampleRate, 125.0, 1.3, 3.2);
                _cabNotch.SetPeaking(_sampleRate, 420.0, 1.5, -2.0);
                _cabPresence.SetPeaking(_sampleRate, 2100.0, 1.1, 1.6);
                _cabFizzTamer.SetPeaking(_sampleRate, 3900.0, 1.2, -3.5);
                _cabLpf1.SetLowPass(_sampleRate, 4600.0, 0.707);
                _cabLpf2.SetLowPass(_sampleRate, 5200.0, 0.707);
                _cabLpf3.SetLowPass(_sampleRate, 5800.0, 0.707);
                break;

            case CabinetModel.Cab2x12Open:
                _irCoeffs[2] = 0.24f;
                _irCoeffs[7] = -0.12f;
                _irCoeffs[14] = 0.10f;
                _irCoeffs[24] = -0.06f;
                _cabHpf.SetHighPass(_sampleRate, 75.0, 0.707);
                _cabResonance.SetPeaking(_sampleRate, 112.0, 1.3, 3.6);
                _cabNotch.SetPeaking(_sampleRate, 390.0, 1.5, -2.0);
                _cabPresence.SetPeaking(_sampleRate, 2000.0, 1.1, 1.8);
                _cabFizzTamer.SetPeaking(_sampleRate, 3800.0, 1.2, -4.0);
                _cabLpf1.SetLowPass(_sampleRate, 4300.0, 0.707);
                _cabLpf2.SetLowPass(_sampleRate, 4900.0, 0.707);
                _cabLpf3.SetLowPass(_sampleRate, 5500.0, 0.707);
                break;

            case CabinetModel.Cab4x12Vintage30:
                _irCoeffs[2] = 0.26f;
                _irCoeffs[6] = -0.15f;
                _irCoeffs[13] = 0.12f;
                _irCoeffs[22] = -0.07f;
                _cabHpf.SetHighPass(_sampleRate, 72.0, 0.75);
                _cabResonance.SetPeaking(_sampleRate, 102.0, 1.4, 4.2);
                _cabNotch.SetPeaking(_sampleRate, 480.0, 1.5, -2.8);
                _cabPresence.SetPeaking(_sampleRate, 2200.0, 1.2, 2.4); // smooth V30 warm upper-mid punch
                _cabFizzTamer.SetPeaking(_sampleRate, 4100.0, 1.3, -5.0); // tames ice-pick fizz
                _cabLpf1.SetLowPass(_sampleRate, 4000.0, 0.707);
                _cabLpf2.SetLowPass(_sampleRate, 4500.0, 0.707);
                _cabLpf3.SetLowPass(_sampleRate, 5000.0, 0.707);
                break;

            case CabinetModel.Cab4x12Modern:
                _irCoeffs[2] = 0.24f;
                _irCoeffs[5] = -0.14f;
                _irCoeffs[11] = 0.11f;
                _irCoeffs[20] = -0.06f;
                _cabHpf.SetHighPass(_sampleRate, 68.0, 0.75);
                _cabResonance.SetPeaking(_sampleRate, 96.0, 1.5, 4.8);
                _cabNotch.SetPeaking(_sampleRate, 460.0, 1.4, -3.6);
                _cabPresence.SetPeaking(_sampleRate, 2400.0, 1.2, 2.2);
                _cabFizzTamer.SetPeaking(_sampleRate, 4000.0, 1.3, -5.5);
                _cabLpf1.SetLowPass(_sampleRate, 3900.0, 0.707);
                _cabLpf2.SetLowPass(_sampleRate, 4400.0, 0.707);
                _cabLpf3.SetLowPass(_sampleRate, 4900.0, 0.707);
                break;

            case CabinetModel.DirectAcoustic:
                _irCoeffs[4] = 0.16f;
                _irCoeffs[13] = 0.10f;
                _irCoeffs[26] = -0.06f;
                _cabHpf.SetHighPass(_sampleRate, 68.0, 0.707);
                _cabResonance.SetPeaking(_sampleRate, 130.0, 1.2, 2.8);
                _cabNotch.SetPeaking(_sampleRate, 440.0, 1.4, -1.8);
                _cabPresence.SetPeaking(_sampleRate, 3200.0, 0.9, 1.5);
                _cabFizzTamer.SetPeaking(_sampleRate, 5500.0, 1.1, -2.0);
                _cabLpf1.SetLowPass(_sampleRate, 7500.0, 0.707);
                _cabLpf2.SetLowPass(_sampleRate, 8800.0, 0.707);
                _cabLpf3.SetLowPass(_sampleRate, 10000.0, 0.707);
                break;

            default:
                _irLength = 1;
                _irCoeffs[0] = 1f;
                break;
        }

        double sumSq = 0.0;
        for (int i = 0; i < _irLength; i++)
        {
            sumSq += _irCoeffs[i] * _irCoeffs[i];
        }

        float norm = sumSq > 1e-6 ? (float)(1.0 / Math.Sqrt(sumSq)) : 1f;
        for (int i = 0; i < _irLength; i++)
        {
            _irCoeffs[i] *= norm;
        }
    }

    public void Reset()
    {
        _gateEnv = 0f;
        _gateGain = 1f;
        _compEnv = 0f;
        _osPrevIn = 0f;
        _tubeSagEnv = 0f;
        _dcPrevX = 0f;
        _dcPrevY = 0f;
        _osUpLpf.Reset();
        _osDownLpf.Reset();
        Array.Clear(_irRing);
        Array.Clear(_modDelay);
        Array.Clear(_delayL);
        Array.Clear(_delayR);
        _delayFbLpL = 0f;
        _delayFbLpR = 0f;
        _phaserAp1 = _phaserAp2 = _phaserAp3 = _phaserAp4 = 0f;
        for (int i = 0; i < 4; i++)
        {
            Array.Clear(_combBufL[i]);
            Array.Clear(_combBufR[i]);
            _combFilterL[i] = 0f;
            _combFilterR[i] = 0f;
        }

        for (int i = 0; i < 2; i++)
        {
            Array.Clear(_apBufL[i]);
            Array.Clear(_apBufR[i]);
        }
    }
}
