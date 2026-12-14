// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;

namespace FretRun.Dsp;

/// <summary>DSP history belongs to a slot, even when two pedals use the same model.
/// Storage is created on the control thread. Only the audio thread mutates filter state.</summary>
internal sealed class PedalProcessor
{
    public PedalModel Model { get; }
    private readonly int _sampleRate;
    private float _gateEnv, _compEnv;
    private float _gateGain = 1;
    private float _threshold;
    private DriveChannel _driveL, _driveR;
    private const int MaxModSamples = 4096;
    private float[] _modDelay = [];
    private int _modWritePos;
    private double _modPhase;
    private float _phaserAp1, _phaserAp2, _phaserAp3, _phaserAp4;
    private readonly float[] _delayL = [], _delayR = [];
    private int _delayWritePos;
    private float _delayFbLpL, _delayFbLpR;
    private int _timeL, _timeR;

    // Stereo Freeverb Reverb (warmly damped comb + allpass filters)
    private readonly float[][] _combBufL = [];
    private readonly float[][] _combBufR = [];
    private readonly int[] _combPosL = new int[4];
    private readonly int[] _combPosR = new int[4];
    private readonly float[] _combFilterL = new float[4];
    private readonly float[] _combFilterR = new float[4];
    private readonly float[][] _apBufL = [];
    private readonly float[][] _apBufR = [];
    private readonly int[] _apPosL = new int[2];
    private readonly int[] _apPosR = new int[2];


    public PedalProcessor(int sampleRate, PedalModel model)
    {
        _sampleRate = sampleRate;
        Model = model;
        if (model is PedalModel.AnalogDelay or PedalModel.DigitalDelay)
        {
            _delayL = new float[sampleRate];
            _delayR = new float[sampleRate];
        }
        if (model is PedalModel.Chorus or PedalModel.Flanger or PedalModel.Vibrato)
            _modDelay = new float[MaxModSamples];

        if (model is not (PedalModel.Hall or PedalModel.Plate)) return;
        double scale = sampleRate / 44100.0 * (model == PedalModel.Plate ? .67 : 1);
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
    }

    public void Configure(PedalSettings p)
    {
        if (p.IsDrive)
        {
            _driveL.Configure(_sampleRate, p);
            _driveR.Configure(_sampleRate, p);
        }
        else if (Model == PedalModel.Dynamics)
            _threshold = MathF.Pow(10f, p.First / 20f);
        else if (Model is PedalModel.AnalogDelay or PedalModel.DigitalDelay)
        {
            _timeL = Math.Clamp((int)(_sampleRate * (p.First / 1000f)), 1, _delayL.Length - 1);
            _timeR = Model == PedalModel.DigitalDelay ? _timeL : Math.Max(1, (int)(_timeL * .75f));
        }
    }

    // A drive immediately before the head shares its oversampling filters.
    public float DriveIntoAmp(float x, PedalSettings p) => _driveL.ProcessDrive(x, p);

    public void Process(ref float left, ref float right, PedalSettings p)
    {
        if (Model == PedalModel.Dynamics)
        {
            float gain = DynamicsGain(Math.Max(MathF.Abs(left), MathF.Abs(right)), p);
            left *= gain;
            right *= gain;
            return;
        }
        if (!p.Enabled) return;
        if (p.IsDrive)
        {
            left = _driveL.Oversample(left, p);
            right = _driveR.Oversample(right, p);
            return;
        }
        switch (Model)
        {
            case PedalModel.AnalogDelay:
            case PedalModel.DigitalDelay:
                if (p.Third > .005f) Delay(ref left, ref right, p);
                break;
            case PedalModel.Hall:
            case PedalModel.Plate:
                if (p.Second > .005f)
                    ProcessReverb(left, right, Math.Clamp(.64f + p.First * .26f, .58f, .9f), p.Second, out left, out right);
                break;
            case PedalModel.Chorus:
            case PedalModel.Flanger:
            case PedalModel.Phaser:
            case PedalModel.Tremolo:
            case PedalModel.Vibrato:
                if (p.Third > .005f) Modulate(ref left, ref right, p);
                break;
        }
    }

    private float DynamicsGain(float peak, PedalSettings p)
    {
        float gain = 1;
        if (p.Enabled)
        {
            _gateEnv += (peak - _gateEnv) * (peak > _gateEnv ? .15f : .0008f);
            float target = _gateEnv >= _threshold ? 1f : _gateEnv >= _threshold * .5f ? _gateEnv / _threshold : 0f;
            _gateGain += (target - _gateGain) * (target > _gateGain ? .08f : .003f);
            gain = _gateGain;
        }
        if (p.Compressor && p.Second > .01f)
        {
            peak *= gain;
            _compEnv += (peak - _compEnv) * (peak > _compEnv ? .04f : .0005f);
            if (_compEnv > .09f) gain *= MathF.Pow(_compEnv / .09f, 1f / (1f + p.Second * 4.5f) - 1f);
            gain *= 1f + p.Second * .75f;
        }
        return gain;
    }

    private void Delay(ref float left, ref float right, PedalSettings p)
    {
        int length = _delayL.Length;
        float tapL = _delayL[(_delayWritePos - _timeL + length) % length];
        float tapR = _delayR[(_delayWritePos - _timeR + length) % length];
        float feedback = Math.Clamp(p.Second, 0, .76f);
        if (Model == PedalModel.AnalogDelay)
        {
            _delayFbLpL = .78f * _delayFbLpL + .22f * tapR;
            _delayFbLpR = .78f * _delayFbLpR + .22f * tapL;
        }
        else
        {
            _delayFbLpL = tapL;
            _delayFbLpR = tapR;
        }
        _delayL[_delayWritePos] = left + _delayFbLpL * feedback;
        _delayR[_delayWritePos] = right + _delayFbLpR * feedback;
        _delayWritePos = (_delayWritePos + 1) % length;
        left += tapL * p.Third;
        right += tapR * p.Third;
    }

    private void Modulate(ref float left, ref float right, PedalSettings p)
    {
        float x = (left + right) * .5f;
        float sin = MathF.Sin((float)_modPhase);
        float cos = MathF.Cos((float)_modPhase);
        _modPhase += Math.Tau * Math.Clamp(p.First, .1f, 10) / _sampleRate;
        if (_modPhase >= Math.Tau) _modPhase -= Math.Tau;
        float depth = Math.Clamp(p.Second, 0, 1);
        float mix = Math.Clamp(p.Third, 0, 1);
        if (Model == PedalModel.Tremolo)
        {
            float level = 1 - depth * mix * (.5f + .5f * sin);
            left *= level;
            right *= level;
            return;
        }
        if (Model == PedalModel.Phaser)
        {
            float f = 240 + (1500 * (.4f + .6f * depth) - 240) * (.5f + .5f * sin);
            float t = MathF.Tan(MathF.PI * f / _sampleRate);
            float a = Math.Clamp((1 - t) / (1 + t), -.95f, .95f);
            float y = AllPass1(x, a, ref _phaserAp1);
            y = AllPass1(y, a, ref _phaserAp2);
            y = AllPass1(y, a, ref _phaserAp3);
            y = AllPass1(y, a, ref _phaserAp4);
            left = left * (1 - mix * .5f) + y * mix;
            right = right * (1 - mix * .5f) - y * mix * .7f;
            return;
        }

        bool flange = Model == PedalModel.Flanger;
        bool vibrato = Model == PedalModel.Vibrato;
        float offset = _sampleRate * (flange ? .002f : vibrato ? .006f : .015f);
        float sweep = _sampleRate * (flange ? .0018f : vibrato ? .002f : .0055f) * depth;
        float wetL = ReadModDelay(offset + sin * sweep);
        float wetR = ReadModDelay(offset + (vibrato ? sin : cos) * sweep);
        _modDelay[_modWritePos] = x + (flange ? .45f * wetL : 0);
        _modWritePos = (_modWritePos + 1) % MaxModSamples;
        float dry = 1 - mix * (vibrato ? 1 : .5f);
        left = left * dry + wetL * mix;
        right = right * dry + wetR * mix;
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
        float damp = Model == PedalModel.Plate ? .18f : .52f;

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

    public void Reset()
    {
        _gateEnv = _compEnv = _delayFbLpL = _delayFbLpR = 0;
        _gateGain = 1;
        _modPhase = 0;
        _phaserAp1 = _phaserAp2 = _phaserAp3 = _phaserAp4 = 0;
        _driveL.Reset();
        _driveR.Reset();
        Array.Clear(_modDelay);
        Array.Clear(_delayL);
        Array.Clear(_delayR);
        Array.Clear(_combFilterL);
        Array.Clear(_combFilterR);
        foreach (var buffer in _combBufL) Array.Clear(buffer);
        foreach (var buffer in _combBufR) Array.Clear(buffer);
        foreach (var buffer in _apBufL) Array.Clear(buffer);
        foreach (var buffer in _apBufR) Array.Clear(buffer);
    }

    private struct DriveChannel
    {
        private BiquadFilter _pedalPreHpf, _pedalMidHump, _pedalToneLpf, _octaveDc, _up, _down;
        private float _previous;

        public void Configure(int rate, PedalSettings p)
        {
            int os = rate * 2;
            bool ts = p.Model == PedalModel.Overdrive;
            _up.SetLowPass(os, rate * .4);
            _down.SetLowPass(os, rate * .38);
            _octaveDc.SetHighPass(os, 55);
            _pedalPreHpf.SetHighPass(os, ts ? 260 : 85);
            if (p.Model == PedalModel.Boost)
                _pedalMidHump.SetHighShelf(os, 1800, (p.Second - .55) * 12);
            else
                _pedalMidHump.SetPeaking(os, 720, 1, ts ? 4.8 : 0);
            _pedalToneLpf.SetLowPass(os, 1300 + Math.Clamp(p.Second, 0, 1) * 3400);
        }

        public float Oversample(float input, PedalSettings p)
        {
            _down.Process(ProcessDrive(_up.Process((_previous + input) * .5f), p));
            _previous = input;
            return _down.Process(ProcessDrive(_up.Process(input), p));
        }

        public void Reset()
        {
            _previous = 0;
            _up.Reset();
            _down.Reset();
            _pedalPreHpf.Reset();
            _pedalToneLpf.Reset();
            _pedalMidHump.Reset();
            _octaveDc.Reset();
        }

        public float ProcessDrive(float x, PedalSettings p)
        {
            float drive = Math.Clamp(p.First, 0f, 1f);
            float level = Math.Clamp(p.Third, 0.1f, 1.5f);

            switch (p.Model)
            {
                case PedalModel.Boost:
                    return GuitarAmpEngine.SoftTubeClip(_pedalMidHump.Process(x) * (1f + drive * 1.8f)) * level;

                case PedalModel.Overdrive:
                    // Classic warm TS808 soft diode clipping with 720 Hz mid focus + clean blend
                    float pre = _pedalMidHump.Process(_pedalPreHpf.Process(x));
                    float driven = GuitarAmpEngine.SoftTubeClip(pre * (1.8f + drive * 6.5f));
                    float mixed = driven * 0.78f + pre * 0.22f;
                    return _pedalToneLpf.Process(mixed) * level;

                case PedalModel.Rat:
                    // Warm-edged op-amp grunge distortion (asymmetric soft-hard knee, no digital buzz)
                    float ratPre = _pedalPreHpf.Process(x) * (2.4f + drive * 11.0f);
                    float clipped = MathF.Atan(ratPre * 1.15f + 0.08f) * 0.6366f - 0.05f;
                    return _pedalToneLpf.Process(clipped) * level * 0.88f;

                case PedalModel.Fuzz:
                    // Thick, wooly dual-stage transistor fuzz with smooth top-end rolloff
                    float s1 = GuitarAmpEngine.SoftTubeClip(x * (2.8f + drive * 10.0f) + 0.06f) - 0.058f;
                    float s2 = GuitarAmpEngine.SoftTubeClip(s1 * (2.0f + drive * 5.0f) - 0.05f) + 0.048f;
                    return _pedalToneLpf.Process(s2) * level * 0.82f;

                case PedalModel.OctaveFuzz:
                    float rectified = MathF.Abs(_pedalPreHpf.Process(x));
                    return _pedalToneLpf.Process(_octaveDc.Process(GuitarAmpEngine.SoftTubeClip(rectified * (3 + drive * 15)))) * level;

                default:
                    return x;
            }
        }
    }
}
