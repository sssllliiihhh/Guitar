// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;

namespace FretRun.Dsp;

/// <summary>
/// High-precision chromatic guitar tuner using a 4096-sample YIN analysis window
/// and exponential smoothing for stable ±1 cent readouts.
/// </summary>
public sealed class TunerEngine
{
    private readonly int _sampleRate;
    private readonly int _windowSize;
    private readonly float[] _ring;
    private readonly float[] _scratch;
    private readonly SignalPreprocessor _preprocessor;
    private readonly PitchDetector _pitchDetector;

    private int _writePos;
    private int _samplesFilled;
    private int _lastMidi = -1;
    private float _smoothedCents;
    private float _smoothedHz;

    public TunerEngine(int sampleRate = 48000, int windowSize = 4096)
    {
        _sampleRate = sampleRate;
        _windowSize = windowSize;
        _ring = new float[windowSize];
        _scratch = new float[windowSize];
        _preprocessor = new SignalPreprocessor(sampleRate, highPassHz: 48f);
        _pitchDetector = new PitchDetector(windowSize)
        {
            YinThreshold = 0.14f,
            MinRms = 0.004f
        };
    }

    public void PushSamples(ReadOnlySpan<float> samples)
    {
        for (int i = 0; i < samples.Length; i++)
        {
            _ring[_writePos] = samples[i];
            _writePos = (_writePos + 1) % _windowSize;
        }

        _samplesFilled = Math.Min(_windowSize, _samplesFilled + samples.Length);
    }

    public TunerReading Analyze()
    {
        if (_samplesFilled < _windowSize)
        {
            return new TunerReading(0f, 0, "--", 0f, 0f, -120f, false);
        }

        // Linearize ring buffer into _scratch without allocations.
        int firstPart = _windowSize - _writePos;
        _ring.AsSpan(_writePos, firstPart).CopyTo(_scratch.AsSpan(0, firstPart));
        _ring.AsSpan(0, _writePos).CopyTo(_scratch.AsSpan(firstPart, _writePos));

        // Measure RMS and preprocess in-place.
        _preprocessor.Reset();
        float rms = _preprocessor.ProcessBuffer(_scratch, _scratch);
        float rmsDb = SignalPreprocessor.ComputeRmsDb(rms);

        if (rms < 0.004f)
        {
            _lastMidi = -1;
            return new TunerReading(0f, 0, "--", 0f, 0f, rmsDb, false);
        }

        var est = _pitchDetector.DetectYin(_scratch, _sampleRate, minHz: 55f, maxHz: 1480f);
        if (est.Hz <= 0f || est.Confidence < 0.65f)
        {
            return new TunerReading(0f, 0, "--", 0f, est.Confidence, rmsDb, false);
        }

        double exactMidi = MusicTheory.HzToMidi(est.Hz);
        int nearestMidi = (int)Math.Round(exactMidi);
        float rawCents = (float)MusicTheory.CentsFromMidi(est.Hz, nearestMidi);

        if (nearestMidi == _lastMidi && MathF.Abs(rawCents - _smoothedCents) < 25f)
        {
            _smoothedCents = 0.72f * _smoothedCents + 0.28f * rawCents;
            _smoothedHz = 0.72f * _smoothedHz + 0.28f * est.Hz;
        }
        else
        {
            _lastMidi = nearestMidi;
            _smoothedCents = rawCents;
            _smoothedHz = est.Hz;
        }

        return new TunerReading(
            _smoothedHz,
            nearestMidi,
            MusicTheory.MidiToNoteName(nearestMidi),
            _smoothedCents,
            est.Confidence,
            rmsDb,
            true);
    }

    public void Reset()
    {
        Array.Clear(_ring);
        _writePos = 0;
        _samplesFilled = 0;
        _lastMidi = -1;
        _smoothedCents = 0f;
        _smoothedHz = 0f;
    }
}
