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

    public GuitarDspPipeline(int sampleRate = 48000, int hopSize = OnsetDetector.DefaultHopSize)
    {
        _sampleRate = sampleRate;
        _hopSize = hopSize;
        _preprocessor = new SignalPreprocessor(sampleRate);
        _onsetDetector = new OnsetDetector(sampleRate, hopSize);
        _pitchDetector = new PitchDetector(4096);
        _chordVerifier = new ChordVerifier();

        _hopScratch = new float[hopSize];
        _history = new float[HistorySize];
        _analysisWindow = new float[4096];

        // ~1920 samples at 48 kHz covers B1 (61.7 Hz) and C2 (65.4 Hz) cleanly while keeping
        // median confirmation latency under 40 ms.
        _pitchWindowSamples = Math.Clamp((int)Math.Round(sampleRate * 0.040), 1024, 2048);
        _confirmDelaySamples = (int)Math.Round(sampleRate * 0.037);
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
        out DetectedNoteEvent confirmedNote)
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

        if (_onsetDetector.ProcessHop(_hopScratch, hopStartSamplePos, out var detectedOnset))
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
        return _pitchDetector.Detect(slice, _sampleRate);
    }

    private DetectedNoteEvent ConfirmPendingOnset(long currentEndSample)
    {
        // Use a window starting ~2 ms after the pick transient so low-string fundamentals (D2/C2/B1)
        // have enough periods while excluding the initial pick click.
        int postAttackAvailable = (int)Math.Clamp(currentEndSample - _pendingOnset.SamplePos - (_sampleRate / 500), 512, _pitchWindowSamples);
        var slice = _analysisWindow.AsSpan(0, postAttackAvailable);
        CopyRecentHistory(slice);

        var est = _pitchDetector.Detect(slice, _sampleRate);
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

    public void Reset()
    {
        _preprocessor.Reset();
        _onsetDetector.Reset();
        Array.Clear(_history);
        _historyWrite = 0;
        _totalSamples = 0;
        _hasPendingOnset = false;
        LastRms = 0f;
    }
}
