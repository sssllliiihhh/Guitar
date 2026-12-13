// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;

namespace FretRun.Dsp;

/// <summary>
/// Allocation-free biquad IIR filter (Direct Form II Transposed) used in tone stacks,
/// pedal pre-emphasis filters, and speaker cabinet resonance shaping.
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
/// Real-time, zero-allocation electric guitar rig emulator:
/// Noise Gate -> Compressor -> Stompbox Overdrive/Distortion/Fuzz -> Tube Amp Head (asymmetric waveshaper + 3-band EQ + Presence)
/// -> Cabinet Speaker Simulator (FIR IR convolution + speaker resonance/rolloff filters) -> Stereo Chorus/Phaser
/// -> Stereo Ping-Pong Analog Delay -> Stereo Freeverb Reverb -> Safety Soft Limiter.
///
/// Safe to invoke directly inside real-time audio callbacks (IAudioProcessor.Process).
/// </summary>
public sealed class GuitarAmpEngine
{
    private const int MaxIrTaps = 128;
    private const int IrMask = MaxIrTaps - 1;
    private const int MaxDelaySamples = 96000; // 1.0 sec @ 96 kHz
    private const int MaxModSamples = 4096;

    private readonly int _sampleRate;
    private volatile GuitarTonePreset _preset = TonePresetLibrary.CleanSparkle;
    private int _presetVersion;
    private int _appliedVersion = -1;

    // Gate & Compressor state
    private float _gateEnv;
    private float _gateGain = 1f;
    private float _compEnv;

    // Pedal filters
    private BiquadFilter _pedalPreHpf;
    private BiquadFilter _pedalMidHump;
    private BiquadFilter _pedalToneLpf;

    // Amp tone stack + DC blockers
    private BiquadFilter _ampInputHpf;
    private BiquadFilter _ampBass;
    private BiquadFilter _ampMid;
    private BiquadFilter _ampTreble;
    private BiquadFilter _ampPresence;
    private float _dcPrevX;
    private float _dcPrevY;

    // Cabinet simulator: FIR convolution + cascaded speaker filters
    private readonly float[] _irCoeffs = new float[MaxIrTaps];
    private readonly float[] _irRing = new float[MaxIrTaps];
    private int _irLength = 64;
    private int _irWritePos;
    private BiquadFilter _cabHpf;
    private BiquadFilter _cabResonance;
    private BiquadFilter _cabPresence;
    private BiquadFilter _cabNotch;
    private BiquadFilter _cabLpf1;
    private BiquadFilter _cabLpf2;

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

    // Stereo Schroeder/Freeverb Reverb (4 comb + 2 allpass per channel, pre-allocated)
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

    // Optional reference tone generator for Guided Tuner (plays target string note through speakers)
    private volatile float _refToneHz;
    private volatile float _refToneGain;
    private double _refTonePhase;

    public GuitarAmpEngine(int sampleRate = 48000)
    {
        _sampleRate = sampleRate > 0 ? sampleRate : 48000;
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

    /// <summary>
    /// Plays or mutes a smooth guitar-like reference pitch (e.g. for tuning strings by ear).
    /// Set hz &lt;= 0 to stop.
    /// </summary>
    public void SetReferenceTone(float hz, float gain = 0.22f)
    {
        _refToneHz = hz;
        _refToneGain = hz > 20f ? Math.Clamp(gain, 0f, 0.5f) : 0f;
    }

    /// <summary>
    /// Loads a custom mono impulse response array (normalized, truncated to MaxIrTaps).
    /// Call from non-RT thread before/during preset updates.
    /// </summary>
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

        // Mix optional tuner reference tone even if guitar monitoring is muted.
        float refHz = _refToneHz;
        float refGain = _refToneGain;
        if (refHz > 20f && refGain > 0.0005f)
        {
            double phaseStep = 2.0 * Math.PI * refHz / _sampleRate;
            for (int i = 0; i < frames; i++)
            {
                // Warm guitar-like reference tone (fundamental + gentle 2nd & 3rd harmonics).
                float s = (float)(Math.Sin(_refTonePhase) * 0.72
                    + Math.Sin(_refTonePhase * 2.0) * 0.20
                    + Math.Sin(_refTonePhase * 3.0) * 0.08) * refGain;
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
        float reverbFb = Math.Clamp(0.66f + preset.ReverbRoomSize * 0.27f, 0.60f, 0.93f);

        for (int i = 0; i < frames; i++)
        {
            float x = monoInput[i];

            // 1. Noise Gate (fast attack, smooth release)
            if (preset.GateEnabled)
            {
                float absX = MathF.Abs(x);
                _gateEnv = absX > _gateEnv ? (0.85f * _gateEnv + 0.15f * absX) : (0.9992f * _gateEnv + 0.0008f * absX);
                float targetGain = _gateEnv >= gateThresh ? 1f : (_gateEnv >= gateThresh * 0.5f ? (_gateEnv / gateThresh) : 0f);
                float coeff = targetGain > _gateGain ? 0.08f : 0.003f;
                _gateGain += (targetGain - _gateGain) * coeff;
                x *= _gateGain;
            }

            // 2. Optical/VCA Compressor Pedal
            if (preset.CompEnabled && preset.CompAmount > 0.01f)
            {
                float absX = MathF.Abs(x);
                _compEnv = absX > _compEnv ? (0.96f * _compEnv + 0.04f * absX) : (0.9995f * _compEnv + 0.0005f * absX);
                float thresh = 0.08f;
                if (_compEnv > thresh)
                {
                    float over = _compEnv / thresh;
                    float ratio = 1f + preset.CompAmount * 5f;
                    float gainRed = MathF.Pow(over, (1f / ratio) - 1f);
                    x *= gainRed;
                }

                x *= 1f + preset.CompAmount * 0.9f;
            }

            // 3. Stompbox Drive / Fuzz Pedal
            if (preset.Pedal != PedalType.None)
            {
                x = ProcessDrivePedal(x, preset);
            }

            // 4. Vacuum-Tube Amp Head (input tighten + asymmetric tube stages + 3-band tone stack)
            x = ProcessAmpHead(x, preset);

            // 5. Speaker Cabinet Simulator (FIR IR + cabinet resonance + high-frequency speaker rolloff)
            if (preset.Cabinet != CabinetModel.Bypass)
            {
                x = ProcessCabinet(x);
            }

            // 6. Stereo Modulation (Chorus / Phaser)
            float left = x;
            float right = x;
            if (preset.Modulation == ModulationType.Chorus && preset.ModMix > 0.005f)
            {
                ProcessChorus(x, preset, modPhaseInc, out left, out right);
            }
            else if (preset.Modulation == ModulationType.Phaser && preset.ModMix > 0.005f)
            {
                ProcessPhaser(x, preset, modPhaseInc, out left, out right);
            }

            // 7. Stereo Ping-Pong Analog Delay
            if (preset.DelayEnabled && preset.DelayMix > 0.005f)
            {
                int readL = (_delayWritePos - delaySamplesL + MaxDelaySamples) % MaxDelaySamples;
                int readR = (_delayWritePos - delaySamplesR + MaxDelaySamples) % MaxDelaySamples;
                float tapL = _delayL[readL];
                float tapR = _delayR[readR];

                // Dark analog feedback low-pass filter
                _delayFbLpL = 0.72f * _delayFbLpL + 0.28f * tapR;
                _delayFbLpR = 0.72f * _delayFbLpR + 0.28f * tapL;

                float fb = Math.Clamp(preset.DelayFeedback, 0f, 0.78f);
                _delayL[_delayWritePos] = left + _delayFbLpL * fb;
                _delayR[_delayWritePos] = right + _delayFbLpR * fb;
                _delayWritePos = (_delayWritePos + 1) % MaxDelaySamples;

                left += tapL * preset.DelayMix;
                right += tapR * preset.DelayMix;
            }

            // 8. Stereo Reverb (Freeverb topology)
            if (preset.ReverbEnabled && preset.ReverbMix > 0.005f)
            {
                ProcessReverb(left, right, reverbFb, preset.ReverbMix, out left, out right);
            }

            // 9. Master Output + Safety Soft Limiter (prevents harsh digital clipping in speakers)
            float outL = MathF.Tanh(left * outScale * 1.1f) * 0.92f;
            float outR = MathF.Tanh(right * outScale * 1.1f) * 0.92f;

            stereoOutput[i * 2] = Math.Clamp(stereoOutput[i * 2] + outL, -0.98f, 0.98f);
            stereoOutput[i * 2 + 1] = Math.Clamp(stereoOutput[i * 2 + 1] + outR, -0.98f, 0.98f);
        }
    }

    private float ProcessDrivePedal(float x, GuitarTonePreset p)
    {
        float drive = Math.Clamp(p.PedalDrive, 0f, 1f);
        float level = Math.Clamp(p.PedalLevel, 0.1f, 1.5f);

        switch (p.Pedal)
        {
            case PedalType.CleanBoost:
                return MathF.Tanh(x * (1f + drive * 2.2f)) * level;

            case PedalType.TubeScreamer:
                // Classic TS808: tight bass cut, 720 Hz mid hump, symmetric soft diode clipping + dry blend.
                float pre = _pedalMidHump.Process(_pedalPreHpf.Process(x));
                float driven = MathF.Tanh(pre * (2.0f + drive * 12.0f));
                float mixed = driven * 0.82f + pre * 0.18f;
                return _pedalToneLpf.Process(mixed) * level;

            case PedalType.RatDistortion:
                // Hard-clipping op-amp + filter control
                float ratPre = _pedalPreHpf.Process(x) * (3.0f + drive * 20.0f);
                float clipped = Math.Clamp(ratPre, -0.75f, 0.75f);
                clipped = MathF.Tanh(clipped * 1.5f);
                return _pedalToneLpf.Process(clipped) * level * 0.85f;

            case PedalType.BigMuffFuzz:
                // Cascaded dual transistor clipping stages with thick sustain
                float s1 = MathF.Tanh(x * (4.0f + drive * 24.0f) + 0.08f);
                float s2 = MathF.Tanh(s1 * (2.5f + drive * 8.0f) - 0.06f);
                return _pedalToneLpf.Process(s2) * level * 0.78f;

            default:
                return x;
        }
    }

    private float ProcessAmpHead(float x, GuitarTonePreset p)
    {
        float g = Math.Clamp(p.AmpGain, 0f, 1f);
        x = _ampInputHpf.Process(x);

        switch (p.Amp)
        {
            case AmpModel.CleanTwin:
                x = MathF.Tanh(x * (1.2f + g * 2.5f));
                break;

            case AmpModel.AcousticPreamp:
                x = MathF.Tanh(x * (1.1f + g * 1.2f));
                break;

            case AmpModel.BluesTweed:
                // Warm asymmetric triode stage (adds musical 2nd harmonic)
                float t1 = MathF.Tanh((x * (1.8f + g * 8.0f)) + 0.12f) - 0.119f;
                x = MathF.Tanh(t1 * (1.2f + g * 2.2f));
                break;

            case AmpModel.BritishCrunch:
                // 2 cascaded preamp tubes + power-amp compression
                float b1 = MathF.Tanh((x * (2.4f + g * 14.0f)) + 0.10f) - 0.099f;
                float b2 = MathF.Tanh((b1 * (1.8f + g * 5.0f)) - 0.08f) + 0.079f;
                x = b2 * 0.85f;
                break;

            case AmpModel.ModernHighGain:
                // 3 tight cascaded high-gain tube stages
                float m1 = MathF.Tanh((x * (3.5f + g * 22.0f)) + 0.14f) - 0.139f;
                float m2 = MathF.Tanh((m1 * (2.2f + g * 8.0f)) - 0.10f) + 0.099f;
                float m3 = MathF.Tanh(m2 * (1.6f + g * 3.5f));
                x = m3 * 0.75f;
                break;
        }

        // Remove any DC offset introduced by asymmetric tube bias.
        float dc = x - _dcPrevX + 0.996f * _dcPrevY;
        _dcPrevX = x;
        _dcPrevY = dc;

        // 3-Band Tone Stack + Presence
        float eq = _ampBass.Process(dc);
        eq = _ampMid.Process(eq);
        eq = _ampTreble.Process(eq);
        eq = _ampPresence.Process(eq);
        return eq;
    }

    private float ProcessCabinet(float x)
    {
        // 1. Short FIR Impulse Response convolution (captures mic placement & cab early reflections)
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

        // 2. Speaker cone resonance, box notch, and steep 24 dB/oct fizz rolloff
        float y = _cabHpf.Process(acc);
        y = _cabResonance.Process(y);
        y = _cabNotch.Process(y);
        y = _cabPresence.Process(y);
        y = _cabLpf1.Process(y);
        y = _cabLpf2.Process(y);
        return y;
    }

    private void ProcessChorus(float x, GuitarTonePreset p, double phaseInc, out float left, out float right)
    {
        _modDelay[_modWritePos] = x;

        float lfoL = MathF.Sin((float)_modPhase);
        float lfoR = MathF.Cos((float)_modPhase);
        _modPhase += phaseInc;
        if (_modPhase > 2.0 * Math.PI) _modPhase -= 2.0 * Math.PI;

        float baseDelay = _sampleRate * 0.014f; // 14 ms center
        float sweep = _sampleRate * 0.005f * p.ModDepth;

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
        float maxF = 1600f * (0.4f + 0.6f * p.ModDepth);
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
        const float damp = 0.35f;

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
        // Drive pedal shaping
        _pedalPreHpf.SetHighPass(_sampleRate, p.Pedal == PedalType.TubeScreamer ? 280.0 : 90.0);
        _pedalMidHump.SetPeaking(_sampleRate, 720.0, 1.1, p.Pedal == PedalType.TubeScreamer ? 6.5 : 0.0);
        double pedalCutoff = 1400.0 + Math.Clamp(p.PedalTone, 0f, 1f) * 5200.0;
        _pedalToneLpf.SetLowPass(_sampleRate, pedalCutoff);

        // Amp input HPF (tightens low-end mud on high gain)
        _ampInputHpf.SetHighPass(_sampleRate, p.Amp == AmpModel.ModernHighGain ? 115.0 : 65.0);

        // 3-band EQ + Presence (-10 dB .. +10 dB around 0.5 neutral)
        _ampBass.SetLowShelf(_sampleRate, 110.0, (p.Bass - 0.5) * 18.0);
        _ampMid.SetPeaking(_sampleRate, p.Amp == AmpModel.ModernHighGain ? 650.0 : 780.0, 1.0, (p.Mid - 0.5) * 16.0);
        _ampTreble.SetHighShelf(_sampleRate, 2800.0, (p.Treble - 0.5) * 16.0);
        _ampPresence.SetPeaking(_sampleRate, 4600.0, 1.2, (p.Presence - 0.5) * 12.0);

        // Speaker cabinet IR + resonance filters
        ConfigureCabinet(p.Cabinet);
    }

    private void ConfigureCabinet(CabinetModel cab)
    {
        // Build short physically-modeled speaker + mic-room early-reflection FIR impulse response
        _irLength = 48;
        Array.Clear(_irCoeffs);
        _irCoeffs[0] = 0.72f;

        switch (cab)
        {
            case CabinetModel.Cab1x12Combo:
                _irCoeffs[3] = 0.24f;
                _irCoeffs[7] = -0.14f;
                _irCoeffs[15] = 0.11f;
                _irCoeffs[26] = -0.06f;
                _cabHpf.SetHighPass(_sampleRate, 85.0, 0.8);
                _cabResonance.SetPeaking(_sampleRate, 120.0, 1.8, 3.5);
                _cabNotch.SetPeaking(_sampleRate, 420.0, 2.0, -2.5);
                _cabPresence.SetPeaking(_sampleRate, 2700.0, 1.4, 3.0);
                _cabLpf1.SetLowPass(_sampleRate, 5400.0, 0.85);
                _cabLpf2.SetLowPass(_sampleRate, 6200.0, 0.707);
                break;

            case CabinetModel.Cab2x12Open:
                _irCoeffs[2] = 0.28f;
                _irCoeffs[6] = -0.16f;
                _irCoeffs[13] = 0.14f;
                _irCoeffs[21] = -0.09f;
                _irCoeffs[34] = 0.05f;
                _cabHpf.SetHighPass(_sampleRate, 78.0, 0.8);
                _cabResonance.SetPeaking(_sampleRate, 108.0, 1.6, 4.0);
                _cabNotch.SetPeaking(_sampleRate, 380.0, 1.8, -2.0);
                _cabPresence.SetPeaking(_sampleRate, 2400.0, 1.3, 3.8);
                _cabLpf1.SetLowPass(_sampleRate, 5000.0, 0.9);
                _cabLpf2.SetLowPass(_sampleRate, 5800.0, 0.707);
                break;

            case CabinetModel.Cab4x12Vintage30:
                _irCoeffs[2] = 0.30f;
                _irCoeffs[5] = -0.22f;
                _irCoeffs[11] = 0.18f;
                _irCoeffs[18] = -0.11f;
                _irCoeffs[29] = 0.06f;
                _cabHpf.SetHighPass(_sampleRate, 72.0, 0.9);
                _cabResonance.SetPeaking(_sampleRate, 98.0, 2.0, 5.0);
                _cabNotch.SetPeaking(_sampleRate, 500.0, 1.8, -3.5);
                _cabPresence.SetPeaking(_sampleRate, 2600.0, 1.5, 5.2); // signature V30 upper-mid bite
                _cabLpf1.SetLowPass(_sampleRate, 4600.0, 0.95);
                _cabLpf2.SetLowPass(_sampleRate, 5200.0, 0.75);
                break;

            case CabinetModel.Cab4x12Modern:
                _irCoeffs[2] = 0.26f;
                _irCoeffs[4] = -0.20f;
                _irCoeffs[9] = 0.16f;
                _irCoeffs[17] = -0.10f;
                _irCoeffs[25] = 0.07f;
                _cabHpf.SetHighPass(_sampleRate, 70.0, 0.95);
                _cabResonance.SetPeaking(_sampleRate, 92.0, 2.1, 5.5);
                _cabNotch.SetPeaking(_sampleRate, 460.0, 1.6, -4.5); // tight modern metal scoop
                _cabPresence.SetPeaking(_sampleRate, 3100.0, 1.6, 4.5);
                _cabLpf1.SetLowPass(_sampleRate, 4500.0, 1.0);
                _cabLpf2.SetLowPass(_sampleRate, 5100.0, 0.8);
                break;

            case CabinetModel.DirectAcoustic:
                _irCoeffs[4] = 0.18f;
                _irCoeffs[12] = 0.12f;
                _irCoeffs[24] = -0.08f;
                _irCoeffs[38] = 0.06f;
                _cabHpf.SetHighPass(_sampleRate, 68.0, 0.707);
                _cabResonance.SetPeaking(_sampleRate, 115.0, 1.4, 2.5);
                _cabNotch.SetPeaking(_sampleRate, 450.0, 1.5, -2.0);
                _cabPresence.SetPeaking(_sampleRate, 4200.0, 1.0, 2.5);
                _cabLpf1.SetLowPass(_sampleRate, 9500.0, 0.707);
                _cabLpf2.SetLowPass(_sampleRate, 11000.0, 0.707);
                break;

            default:
                _irLength = 1;
                _irCoeffs[0] = 1f;
                break;
        }

        // Normalize IR energy so cabinet switching keeps consistent loudness.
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
        _dcPrevX = 0f;
        _dcPrevY = 0f;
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
