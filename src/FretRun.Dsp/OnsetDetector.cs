// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;

namespace FretRun.Dsp;

/// <summary>
/// Real-time guitar onset detector combining half-wave rectified log-compressed spectral flux
/// and high-frequency content (HFC), adaptive median+MAD thresholding, refractory gating,
/// and sub-hop energy-front refinement for ~2–4 ms onset timing accuracy.
/// </summary>
public sealed class OnsetDetector
{
    public const int DefaultHopSize = 128;
    public const int DefaultFftSize = 512;

    private readonly int _sampleRate;
    private readonly int _hopSize;
    private readonly int _fftSize;
    private readonly int _minInterOnsetSamples;
    private readonly Radix2Fft _fft;

    private readonly float[] _ringWindow;
    private readonly float[] _real;
    private readonly float[] _imag;
    private readonly float[] _mag;
    private readonly float[] _prevMag;
    private readonly float[] _noveltyHistory;
    private readonly float[] _sortedScratch;
    private readonly float[] _devScratch;

    private int _historyPos;
    private int _historyCount;
    private long _lastOnsetSample = -100000;
    private float _prevNovelty;
    private float _prevPrevNovelty;
    private float _prevHopRms;
    private long _totalSamplesProcessed;

    public OnsetDetector(
        int sampleRate = 48000,
        int hopSize = DefaultHopSize,
        int fftSize = DefaultFftSize,
        double minInterOnsetMs = 40.0)
    {
        _sampleRate = sampleRate;
        _hopSize = hopSize;
        _fftSize = fftSize;
        _minInterOnsetSamples = (int)Math.Round(sampleRate * (minInterOnsetMs / 1000.0));
        _fft = new Radix2Fft(fftSize);

        _ringWindow = new float[fftSize];
        _real = new float[fftSize];
        _imag = new float[fftSize];
        _mag = new float[(fftSize / 2) + 1];
        _prevMag = new float[(fftSize / 2) + 1];
        _noveltyHistory = new float[32];
        _sortedScratch = new float[32];
        _devScratch = new float[32];
    }

    public int HopSize => _hopSize;
    public float AdaptiveMultiplier { get; set; } = 3.2f;
    public float MinAbsoluteFlux { get; set; } = 0.65f;
    public float MinRmsThreshold { get; set; } = 0.008f;

    /// <summary>
    /// Softer percussive local peak from the most recent hop (used for score-informed dead-note 'x' detection
    /// without lowering the strict onset threshold for pitched notes).
    /// </summary>
    public bool HasSoftPercussivePeak { get; private set; }
    public OnsetEvent SoftPercussivePeak { get; private set; }

    public void AcknowledgeOnset(long samplePos)
    {
        if (samplePos > _lastOnsetSample)
        {
            _lastOnsetSample = samplePos;
        }
    }

    /// <summary>
    /// Processes exactly one hop of preprocessed mono samples.
    /// Returns an OnsetEvent if a new note attack peaked on the previous hop.
    /// </summary>
    public bool ProcessHop(ReadOnlySpan<float> hop, long hopStartSamplePos, out OnsetEvent onset)
    {
        onset = default;
        if (hop.Length != _hopSize)
        {
            throw new ArgumentException($"Expected hop of {_hopSize} samples, got {hop.Length}.", nameof(hop));
        }

        // Shift rolling FFT analysis window and append new hop.
        int keep = _fftSize - _hopSize;
        Array.Copy(_ringWindow, _hopSize, _ringWindow, 0, keep);
        hop.CopyTo(_ringWindow.AsSpan(keep, _hopSize));

        float hopRms = ComputeRms(hop);

        _fft.ApplyHannWindow(_ringWindow, _real, _imag);
        _fft.Forward(_real, _imag);
        _fft.ComputeMagnitude(_real, _imag, _mag);

        // Half-wave rectified log-compressed spectral flux + mild HFC weighting.
        float flux = 0f;
        int bins = _mag.Length;
        for (int k = 1; k < bins; k++)
        {
            float curr = MathF.Log(1f + 10f * _mag[k]);
            float prev = MathF.Log(1f + 10f * _prevMag[k]);
            float diff = curr - prev;
            if (diff > 0f)
            {
                float hfcWeight = 1f + (0.6f * k / bins);
                flux += diff * hfcWeight;
            }
        }

        // Normalize across bins so thresholds are roughly invariant to FFT size.
        float novelty = flux / (bins * 0.12f);

        // Save magnitude for next hop.
        Array.Copy(_mag, _prevMag, bins);

        // Compute adaptive threshold (median + k * MAD) BEFORE pushing current novelty.
        float threshold = ComputeAdaptiveThreshold();

        // Update circular history.
        _noveltyHistory[_historyPos] = novelty;
        _historyPos = (_historyPos + 1) % _noveltyHistory.Length;
        if (_historyCount < _noveltyHistory.Length)
        {
            _historyCount++;
        }

        bool triggered = false;
        HasSoftPercussivePeak = false;
        SoftPercussivePeak = default;

        // 3-point local peak check on _prevNovelty (latency = 1 hop = ~2.7 ms).
        if (_totalSamplesProcessed >= _hopSize * 2
            && _prevNovelty > _prevPrevNovelty
            && _prevNovelty >= novelty)
        {
            float peakRms = MathF.Max(hopRms, _prevHopRms);
            bool isFullOnset = _prevNovelty > threshold
                && _prevNovelty > MinAbsoluteFlux
                && peakRms >= MinRmsThreshold;
            bool isSoftPeak = isFullOnset
                || (_prevNovelty > threshold * 0.65f
                    && _prevNovelty >= 0.20f
                    && peakRms >= 0.003f);

            if (isSoftPeak)
            {
                long candidatePeakSample = hopStartSamplePos - _hopSize;
                long refinedSample = RefineOnsetSample(candidatePeakSample);

                if (refinedSample - _lastOnsetSample >= _minInterOnsetSamples)
                {
                    var ev = new OnsetEvent(refinedSample, _prevNovelty, refinedSample / (double)_sampleRate);
                    HasSoftPercussivePeak = true;
                    SoftPercussivePeak = ev;

                    if (isFullOnset)
                    {
                        _lastOnsetSample = refinedSample;
                        onset = ev;
                        triggered = true;
                    }
                }
            }
        }

        _prevPrevNovelty = _prevNovelty;
        _prevNovelty = novelty;
        _prevHopRms = hopRms;
        _totalSamplesProcessed += _hopSize;

        return triggered;
    }

    /// <summary>
    /// Refines the onset sample within the analysis window by locating where short-term
    /// envelope first crosses 25% of peak attack amplitude.
    /// </summary>
    private long RefineOnsetSample(long peakHopStartSample)
    {
        // Search the last 3 hops stored in _ringWindow (covers the attack front).
        int searchLen = Math.Min(_ringWindow.Length, _hopSize * 3);
        int startIdx = _ringWindow.Length - searchLen;

        float maxAbs = 0f;
        for (int i = startIdx; i < _ringWindow.Length; i++)
        {
            float a = MathF.Abs(_ringWindow[i]);
            if (a > maxAbs)
            {
                maxAbs = a;
            }
        }

        if (maxAbs < 1e-5f)
        {
            return Math.Max(0, peakHopStartSample);
        }

        float gate = maxAbs * 0.22f;
        int firstCross = -1;
        for (int i = startIdx; i < _ringWindow.Length; i++)
        {
            if (MathF.Abs(_ringWindow[i]) >= gate)
            {
                firstCross = i;
                break;
            }
        }

        if (firstCross < 0)
        {
            return Math.Max(0, peakHopStartSample);
        }

        // The end of _ringWindow corresponds to (peakHopStartSample + 2 * _hopSize).
        long windowEndSample = peakHopStartSample + (2L * _hopSize);
        long windowStartSample = windowEndSample - _ringWindow.Length;
        return Math.Max(0, windowStartSample + firstCross);
    }

    private float ComputeAdaptiveThreshold()
    {
        int n = _historyCount;
        if (n < 4)
        {
            return MinAbsoluteFlux;
        }

        for (int i = 0; i < n; i++)
        {
            _sortedScratch[i] = _noveltyHistory[i];
        }

        Array.Sort(_sortedScratch, 0, n);
        float median = _sortedScratch[n / 2];

        for (int i = 0; i < n; i++)
        {
            _devScratch[i] = MathF.Abs(_noveltyHistory[i] - median);
        }

        Array.Sort(_devScratch, 0, n);
        float mad = _devScratch[n / 2];

        return median + AdaptiveMultiplier * (mad + 0.12f);
    }

    private static float ComputeRms(ReadOnlySpan<float> samples)
    {
        double sumSq = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            sumSq += samples[i] * samples[i];
        }

        return samples.Length > 0 ? MathF.Sqrt((float)(sumSq / samples.Length)) : 0f;
    }

    public void Reset()
    {
        Array.Clear(_ringWindow);
        Array.Clear(_prevMag);
        Array.Clear(_noveltyHistory);
        _historyPos = 0;
        _historyCount = 0;
        _lastOnsetSample = -100000;
        _prevNovelty = 0f;
        _prevPrevNovelty = 0f;
        _prevHopRms = 0f;
        _totalSamplesProcessed = 0;
    }
}
