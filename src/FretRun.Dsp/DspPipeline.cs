// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;

namespace FretRun.Dsp;

/// <summary>
/// Confirmed monophonic note detection emitted after an onset's pitch window completes (~21–43 ms after onset).
/// OnsetSamplePos preserves the exact attack time (~3 ms accuracy).
/// </summary>
public readonly record struct DetectedNoteEvent(
    long OnsetSamplePos,
    double OnsetTimeSec,
    float Strength,
    float PitchHz,
    float PitchConfidence,
    int NearestMidi,
    double ConfirmationLatencyMs);

/// <summary>
/// Streaming guitar DSP pipeline combining preprocessing, onset detection,
/// decoupled pitch confirmation (onset time for timing, 1024/2048 window for pitch),
/// and a rolling audio history buffer for score-informed chord verification.
/// </summary>
public sealed class GuitarDspPipeline
{
    private const int HistorySize = 8192;

    private readonly int _sampleRate;
    private readonly int _hopSize;
    private readonly SignalPreprocessor _preprocessor;
    private readonly OnsetDetector _onsetDetector;
    private readonly PitchDetector _pitchDetector;
    private readonly ChordVerifier _chordVerifier;

    private readonly float[] _hopScratch;
    private readonly float[] _onsetScratch;
    private readonly float[] _history;
    private readonly float[] _analysisWindow;
    private int _historyWrite;
    private long _totalSamples;

    // Pending onset waiting for post-attack pitch confirmation window (~32 ms).
    private bool _hasPendingOnset;
    private OnsetEvent _pendingOnset;
    private long _pendingConfirmSample;
    private readonly int _confirmDelaySamples;
    private readonly int _pitchWindowSamples;
    private int _quietSamples;
    private bool _quietAttackArmed = true;
    private readonly float _onsetLevelRelease;
    private float _onsetLevel;

    public GuitarDspPipeline(int sampleRate = 48000, int hopSize = OnsetDetector.DefaultHopSize)
    {
        _sampleRate = sampleRate;
        _hopSize = hopSize;
        _preprocessor = new SignalPreprocessor(sampleRate);
        _onsetDetector = new OnsetDetector(sampleRate, hopSize);
        _pitchDetector = new PitchDetector(4096);
        _chordVerifier = new ChordVerifier();

        _hopScratch = new float[hopSize];
        _onsetScratch = new float[hopSize];
        _history = new float[HistorySize];
        _analysisWindow = new float[4096];

        // ~1920 samples at 48 kHz covers B1 (61.7 Hz) and C2 (65.4 Hz) cleanly while keeping
        // median confirmation latency under 40 ms.
        _pitchWindowSamples = Math.Clamp((int)Math.Round(sampleRate * 0.040), 1024, 2048);
        _confirmDelaySamples = (int)Math.Round(sampleRate * 0.037);
        _onsetLevelRelease = MathF.Exp(-hopSize / (sampleRate * 0.25f));
    }

    public int SampleRate => _sampleRate;
    public int HopSize => _hopSize;
    public OnsetDetector OnsetDetector => _onsetDetector;
    public PitchDetector PitchDetector => _pitchDetector;
    public ChordVerifier ChordVerifier => _chordVerifier;
    public float LastRms { get; private set; }

    /// <summary>
    /// Processes one hop of raw mono input samples.
    /// Emits immediate OnsetEvent (if any) and confirmed DetectedNoteEvent (if a pending onset matured).
    /// </summary>
    public void ProcessHop(
        ReadOnlySpan<float> rawHop,
        long hopStartSamplePos,
        out bool hasOnset,
        out OnsetEvent onset,
        out bool hasConfirmedNote,
        out DetectedNoteEvent confirmedNote,
        bool acceptSoftAttacks = false)
    {
        hasOnset = false;
        onset = default;
        hasConfirmedNote = false;
        confirmedNote = default;

        LastRms = _preprocessor.ProcessBuffer(rawHop, _hopScratch);

        // Append preprocessed hop to circular history buffer.
        for (int i = 0; i < _hopSize; i++)
        {
            _history[_historyWrite] = _hopScratch[i];
            _historyWrite = (_historyWrite + 1) % HistorySize;
        }

        _totalSamples = hopStartSamplePos + _hopSize;

        // Normalize the detector input against its recent level and keep the estimated noise
        // below the onset detector's RMS threshold.
        _onsetLevel = MathF.Max(LastRms, _onsetLevel * _onsetLevelRelease);
        float levelGain = 0.05f / MathF.Max(_onsetLevel, 0.0015f);
        float noiseGainLimit = 0.0025f / MathF.Max(_preprocessor.NoiseFloorRms, 0.00001f);
        float gain = MathF.Max(1f, MathF.Min(levelGain, noiseGainLimit));
        for (int i = 0; i < _hopSize; i++)
            _onsetScratch[i] = _hopScratch[i] * gain;
        bool detectedAttack = _onsetDetector.ProcessHop(_onsetScratch, hopStartSamplePos, out var detectedOnset);
        // A quiet, clean note can rise out of silence with little spectral flux.
        // Require a quiet interval before this detector can trigger again on a ringing string.
        float quietThreshold = MathF.Max(0.00035f, _preprocessor.NoiseFloorRms * 1.5f);
        bool quietAttack = _quietAttackArmed && LastRms >= MathF.Max(0.0006f, quietThreshold * 1.3f);
        if (LastRms < quietThreshold)
        {
            _quietSamples += _hopSize;
            if (_quietSamples >= _sampleRate / 40)
            {
                _quietAttackArmed = true;
                _quietSamples = 0;
            }
        }
        else
        {
            _quietSamples = 0;
            if (quietAttack) _quietAttackArmed = false;
        }

        if (!detectedAttack && acceptSoftAttacks && !_hasPendingOnset)
        {
            if (_onsetDetector.HasSoftPercussivePeak)
            {
                detectedOnset = _onsetDetector.SoftPercussivePeak;
                detectedAttack = true;
            }
            else if (quietAttack)
            {
                detectedOnset = new OnsetEvent(hopStartSamplePos, 0f, hopStartSamplePos / (double)_sampleRate);
                detectedAttack = true;
            }

            if (detectedAttack) _onsetDetector.AcknowledgeOnset(detectedOnset.SamplePos);
        }

        if (detectedAttack)
        {
            // If another onset arrived before the previous matured, finalize the previous one immediately.
            if (_hasPendingOnset)
            {
                confirmedNote = ConfirmPendingOnset(_totalSamples);
                hasConfirmedNote = true;
            }

            hasOnset = true;
            onset = detectedOnset;
            _hasPendingOnset = true;
            _pendingOnset = detectedOnset;
            _pendingConfirmSample = detectedOnset.SamplePos + _confirmDelaySamples;
        }

        if (_hasPendingOnset && _totalSamples >= _pendingConfirmSample)
        {
            confirmedNote = ConfirmPendingOnset(_totalSamples);
            hasConfirmedNote = true;
            _hasPendingOnset = false;
        }
    }

    /// <summary>
    /// Copies the most recent <paramref name="sampleCount"/> preprocessed samples into <paramref name="destination"/>.
    /// </summary>
    public void CopyRecentHistory(Span<float> destination)
    {
        int count = Math.Min(destination.Length, HistorySize);
        int start = (_historyWrite - count + HistorySize) % HistorySize;
        int first = Math.Min(count, HistorySize - start);
        _history.AsSpan(start, first).CopyTo(destination[..first]);
        int rem = count - first;
        if (rem > 0)
        {
            _history.AsSpan(0, rem).CopyTo(destination.Slice(first, rem));
        }
    }

    /// <summary>
    /// Runs score-informed chord verification on the most recent 4096 samples of preprocessed audio.
    /// </summary>
    public ChordVerification VerifyRecentChord(ReadOnlySpan<int> expectedMidi, int windowSamples = 3072)
    {
        int len = Math.Clamp(windowSamples, 1024, _analysisWindow.Length);
        var slice = _analysisWindow.AsSpan(0, len);
        CopyRecentHistory(slice);
        return _chordVerifier.Verify(slice, _sampleRate, expectedMidi);
    }

    public ChordVerification VerifyRecentChord(ReadOnlySpan<int> expectedMidi, ChordVerifyOptions options, int windowSamples = 3072)
    {
        int len = Math.Clamp(windowSamples, 1024, _analysisWindow.Length);
        var slice = _analysisWindow.AsSpan(0, len);
        CopyRecentHistory(slice);
        return _chordVerifier.Verify(slice, _sampleRate, expectedMidi, options);
    }

    /// <summary>
    /// Estimates pitch on the most recent <paramref name="windowSamples"/> of preprocessed audio
    /// (useful for tracking pitch curves during bends/slides/vibrato).
    /// </summary>
    public PitchEstimate EstimateRecentPitch(int windowSamples = 1536)
    {
        int len = Math.Clamp(windowSamples, 512, _analysisWindow.Length);
        var slice = _analysisWindow.AsSpan(0, len);
        CopyRecentHistory(slice);
        return DetectPitch(slice);
    }

    private DetectedNoteEvent ConfirmPendingOnset(long currentEndSample)
    {
        // Use a window starting ~2 ms after the pick transient so low-string fundamentals (D2/C2/B1)
        // have enough periods while excluding the initial pick click.
        int postAttackAvailable = (int)Math.Clamp(currentEndSample - _pendingOnset.SamplePos - (_sampleRate / 500), 512, _pitchWindowSamples);
        var slice = _analysisWindow.AsSpan(0, postAttackAvailable);
        CopyRecentHistory(slice);

        var est = DetectPitch(slice);
        int midi = est.Hz > 0f ? (int)Math.Round(MusicTheory.HzToMidi(est.Hz)) : 0;
        double latencyMs = (currentEndSample - _pendingOnset.SamplePos) * 1000.0 / _sampleRate;

        return new DetectedNoteEvent(
            _pendingOnset.SamplePos,
            _pendingOnset.TimeSec,
            _pendingOnset.Strength,
            est.Hz,
            est.Confidence,
            midi,
            latencyMs);
    }

    private PitchEstimate DetectPitch(Span<float> window)
    {
        float peak = 0f;
        foreach (float sample in window)
            peak = MathF.Max(peak, MathF.Abs(sample));
        float scale = MathF.Max(1f, 0.15f / MathF.Max(peak, 0.003f));
        for (int i = 0; i < window.Length; i++)
            window[i] *= scale;
        return _pitchDetector.Detect(window, _sampleRate);
    }

    public bool HasNewAttack(long onsetSample)
    {
        int before = _sampleRate * 16 / 1000;
        int after = _sampleRate * 20 / 1000;
        long age = _totalSamples - onsetSample;
        if (age < after || age + before > HistorySize) return false;

        int start = (_historyWrite - (int)age - before + HistorySize) % HistorySize;
        double beforeEnergy = 0;
        for (int i = 0; i < before; i++)
        {
            float sample = _history[(start + i) % HistorySize];
            beforeEnergy += sample * sample;
        }
        double attackEnergy = 0;
        for (int i = 0; i < after; i++)
        {
            float sample = _history[(start + before + i) % HistorySize];
            attackEnergy += sample * sample;
        }
        return attackEnergy * before > beforeEnergy * after * 1.8;
    }

    public void Reset()
    {
        _preprocessor.Reset();
        _onsetDetector.Reset();
        Array.Clear(_history);
        _historyWrite = 0;
        _totalSamples = 0;
        _hasPendingOnset = false;
        _quietSamples = 0;
        _quietAttackArmed = true;
        _onsetLevel = 0f;
        LastRms = 0f;
    }
}
