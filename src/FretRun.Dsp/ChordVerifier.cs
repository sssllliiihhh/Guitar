// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;

namespace FretRun.Dsp;

/// <summary>
/// Score-informed polyphonic chord verifier using parabolic spectral peak-picking on an 8192-point FFT.
/// Peak-picking eliminates Hann main-lobe skirt leakage between adjacent semitones, letting us distinguish
/// even 1-semitone chord differences (e.g., Em vs E major, Am vs A major, C vs Cm) cleanly.
/// </summary>
public readonly record struct ChordVerifyOptions(
    float MinSignalRms = 0.008f,
    float MinScoreThreshold = 0.58f,
    float MaxForeignRatio = 0.11f,
    float CentsTolerance = 42f,
    float WrongStringThreshold = 0.22f,
    bool AllowTwoOfThree = false,
    bool RequirePitchClasses = false)
{
    public static ChordVerifyOptions Relaxed { get; } = new(
        MinSignalRms: 0.004f,
        MinScoreThreshold: 0.40f,
        MaxForeignRatio: 0.30f,
        CentsTolerance: 65f,
        WrongStringThreshold: 0.40f,
        AllowTwoOfThree: true);
}

public sealed class ChordVerifier : IChordVerifier
{
    private const int FftSize = 8192;
    private const int MaxPeaks = 256;

    private readonly Radix2Fft _fft = new(FftSize);
    private readonly float[] _real = new float[FftSize];
    private readonly float[] _imag = new float[FftSize];
    private readonly float[] _mag = new float[(FftSize / 2) + 1];
    private readonly float[] _peakHz = new float[MaxPeaks];
    private readonly float[] _peakAmp = new float[MaxPeaks];

    public float MinSignalRms { get; set; } = 0.008f;
    public float MinScoreThreshold { get; set; } = 0.58f;
    public float MaxForeignRatio { get; set; } = 0.11f;

    public ChordVerification Verify(ReadOnlySpan<float> window, int sampleRate, ReadOnlySpan<int> expectedMidi) =>
        Verify(window, sampleRate, expectedMidi, new ChordVerifyOptions(MinSignalRms, MinScoreThreshold, MaxForeignRatio));

    public ChordVerification Verify(ReadOnlySpan<float> window, int sampleRate, ReadOnlySpan<int> expectedMidi, ChordVerifyOptions options)
    {
        if (window.Length < 512 || expectedMidi.Length == 0)
        {
            return new ChordVerification(0f, 0, expectedMidi.Length, 1f, false);
        }

        double sumSq = 0.0;
        for (int i = 0; i < window.Length; i++)
        {
            sumSq += window[i] * window[i];
        }

        float rms = MathF.Sqrt((float)(sumSq / window.Length));
        if (rms < options.MinSignalRms)
        {
            return new ChordVerification(0f, 0, expectedMidi.Length, 1f, false);
        }

        int analysisLen = Math.Min(window.Length, FftSize);
        _fft.ApplyWindowAndZeroPad(window[..analysisLen], _real, _imag);
        _fft.Forward(_real, _imag);
        _fft.ComputeMagnitude(_real, _imag, _mag);

        // 1. Extract sharp local spectral peaks with parabolic frequency interpolation.
        int peakCount = ExtractSpectralPeaks(sampleRate, options.RequirePitchClasses ? .018f : .035f);
        if (peakCount == 0)
        {
            return new ChordVerification(0f, 0, expectedMidi.Length, 1f, false);
        }

        // 2. Deduplicate expected MIDI notes onto stack.
        Span<int> uniqueExpected = stackalloc int[Math.Min(expectedMidi.Length, 12)];
        int expectedCount = 0;
        for (int i = 0; i < expectedMidi.Length && expectedCount < uniqueExpected.Length; i++)
        {
            int m = expectedMidi[i];
            bool dup = false;
            for (int j = 0; j < expectedCount; j++)
            {
                if (uniqueExpected[j] == m)
                {
                    dup = true;
                    break;
                }
            }

            if (!dup)
            {
                uniqueExpected[expectedCount++] = m;
            }
        }

        // 3. Measure harmonic-peak salience for every expected note.
        Span<float> expectedEnergy = stackalloc float[expectedCount];
        Span<float> fundamentalEnergy = stackalloc float[expectedCount];
        float maxExpected = 0f;
        float totalExpected = 0f;
        float maxFundamental = 0f;
        int expectedClasses = 0, heardClasses = 0;

        // Track which extracted peaks are explained by expected notes' harmonics (1..8).
        Span<bool> peakExplained = stackalloc bool[peakCount];

        float cents1 = options.CentsTolerance;
        float cents2 = MathF.Max(40f, options.CentsTolerance - 2f);
        float cents3 = MathF.Max(38f, options.CentsTolerance - 4f);
        float centsUpper = MathF.Max(48f, options.CentsTolerance + 6f);

        for (int i = 0; i < expectedCount; i++)
        {
            int m = uniqueExpected[i];
            float f1 = MatchPeak(m, 1, peakCount, centsTol: cents1, peakExplained);
            if (options.RequirePitchClasses)
            {
                // An open bass string can supply several upper harmonics of a chord
                // on its own. Require a fundamental for each distinct chord tone.
                int bit = 1 << (m % 12);
                expectedClasses |= bit;
                fundamentalEnergy[i] = f1;
                maxFundamental = MathF.Max(maxFundamental, f1);
            }
            float f2 = MatchPeak(m, 2, peakCount, centsTol: cents2, peakExplained);
            float f3 = MatchPeak(m, 3, peakCount, centsTol: cents3, peakExplained);
            float f4 = MatchPeak(m, 4, peakCount, centsTol: cents3, peakExplained);
            // Mark all harmonics up to 1600 Hz as explained so upper overtones of low strings
            // (e.g., 9th..15th harmonics of E2/F2/G2) are never miscounted as foreign notes.
            double fundHz = MusicTheory.MidiToHz(m);
            for (int h = 5; h <= 18 && fundHz * h <= 1650.0; h++)
            {
                MatchPeak(m, h, peakCount, centsTol: centsUpper, peakExplained);
            }

            // Weight fundamental + 2nd + 3rd harmonics; compensate slightly for higher strings decaying faster.
            float registerBoost = 1f + Math.Max(0, m - 52) * 0.035f;
            float salience = (f1 * 1.2f + f2 * 0.85f + f3 * 0.55f + f4 * 0.30f) * registerBoost;
            expectedEnergy[i] = salience;
            totalExpected += salience;
            if (salience > maxExpected)
            {
                maxExpected = salience;
            }
        }

        if (options.RequirePitchClasses)
        {
            float fundamentalFloor = maxFundamental * 0.08f;
            for (int i = 0; i < expectedCount; i++)
            {
                if (maxFundamental > 0f && fundamentalEnergy[i] >= fundamentalFloor)
                {
                    heardClasses |= 1 << (uniqueExpected[i] % 12);
                }
            }
        }

        // Also mark intermodulation products of expected fundamentals (power chords / dyads under overdrive).
        if (expectedCount is >= 2 and <= 3)
        {
            for (int i = 0; i < expectedCount; i++)
            {
                double fa = MusicTheory.MidiToHz(uniqueExpected[i]);
                for (int j = i + 1; j < expectedCount; j++)
                {
                    double fb = MusicTheory.MidiToHz(uniqueExpected[j]);
                    int interval = Math.Abs(uniqueExpected[j] - uniqueExpected[i]) % 12;
                    if (interval is 5 or 7) // Perfect fifth / fourth power chord dyad
                    {
                        double sum = fa + fb;
                        for (int h = 1; h <= 4; h++)
                        {
                            MarkFrequencyExplained(sum * h, peakCount, 45f, peakExplained);
                        }

                        MarkFrequencyExplained(2.0 * fa + fb, peakCount, 45f, peakExplained);
                        MarkFrequencyExplained(2.0 * (2.0 * fa + fb), peakCount, 45f, peakExplained);
                        MarkFrequencyExplained(2.0 * fb + fa, peakCount, 45f, peakExplained);
                        MarkFrequencyExplained(2.0 * (2.0 * fb + fa), peakCount, 45f, peakExplained);
                        if (2.0 * fb > fa)
                        {
                            MarkFrequencyExplained(2.0 * fb - fa, peakCount, 45f, peakExplained);
                        }

                        // Higher-order IMD on virtual sub-fundamental |fb - fa| above 250 Hz (keeps low wrong fundamentals strictly checked)
                        double fDiff = Math.Abs(fb - fa);
                        if (fDiff > 25.0)
                        {
                            for (int k = 7; k <= 30 && k * fDiff <= 1350.0; k++)
                            {
                                MarkFrequencyExplained(k * fDiff, peakCount, 42f, peakExplained);
                            }
                        }
                    }
                }
            }
        }

        if (maxExpected < 1e-4f)
        {
            return new ChordVerification(0f, 0, expectedCount, 1f, false);
        }

        // Count matched expected notes.
        int matched = 0;
        float presenceFloor = maxExpected * 0.08f;
        for (int i = 0; i < expectedCount; i++)
        {
            if (expectedEnergy[i] >= presenceFloor)
            {
                matched++;
            }
        }

        // 4. Sum unexplained spectral peaks in the guitar fundamental + low-harmonic band (70..1250 Hz),
        //    AND check for a coherent wrong note (unexplained peak whose 2nd harmonic is ALSO unexplained).
        float explainedEnergy = 0f;
        float unexplainedEnergy = 0f;
        float maxUnexplainedHarmonicPair = 0f;

        for (int p = 0; p < peakCount; p++)
        {
            float hz = _peakHz[p];
            if (hz < 70f || hz > 1250f)
            {
                continue;
            }

            if (peakExplained[p])
            {
                explainedEnergy += _peakAmp[p];
            }
            else
            {
                unexplainedEnergy += _peakAmp[p];

                // Check whether 2 * hz also appears as a spectral peak (even if 2*hz overlaps a 5th harmonic of a lower root,
                // e.g. G#3 wrong major-3rd in Em whose 2nd harmonic G#4 overlaps E2's 5th harmonic).
                float pairAmp = 0f;
                for (int q = p + 1; q < peakCount; q++)
                {
                    if (Math.Abs(MusicTheory.CentsDifference(_peakHz[q], hz * 2f)) <= 45.0)
                    {
                        pairAmp = _peakAmp[p] + (_peakAmp[q] * (peakExplained[q] ? 0.55f : 1.0f));
                        break;
                    }
                }

                if (pairAmp > maxUnexplainedHarmonicPair)
                {
                    maxUnexplainedHarmonicPair = pairAmp;
                }
            }
        }

        float totalBand = explainedEnergy + unexplainedEnergy;
        float foreignRatio = totalBand > 1e-5f ? unexplainedEnergy / totalBand : 1f;
        float avgExpectedPeak = totalExpected / Math.Max(1, expectedCount);
        bool hasClearWrongString = maxUnexplainedHarmonicPair > avgExpectedPeak * options.WrongStringThreshold;

        float matchRatio = matched / (float)expectedCount;
        bool penalizeWrongPair = expectedCount >= 3 && hasClearWrongString;
        float score = Math.Clamp(matchRatio * (1f - 1.5f * foreignRatio) * (penalizeWrongPair ? 0.55f : 1f), 0f, 1f);

        int requiredMatches = expectedCount <= 2
            ? expectedCount
            : (options.AllowTwoOfThree && expectedCount == 3 ? 2 : (int)Math.Ceiling(0.75 * expectedCount));

        // 2-note power chords require 100% of expected notes to match, so we can allow slightly
        // more broadband overdrive intermodulation energy without hurting wrong-note rejection.
        float effectiveMaxForeign = expectedCount <= 2 ? MathF.Max(options.MaxForeignRatio, 0.22f) : options.MaxForeignRatio;

        bool isMatch = matched >= requiredMatches
            && heardClasses == expectedClasses
            && (expectedCount <= 2 || !hasClearWrongString)
            && foreignRatio <= effectiveMaxForeign
            && score >= options.MinScoreThreshold;

        return new ChordVerification(score, matched, expectedCount, foreignRatio, isMatch);
    }

    private int ExtractSpectralPeaks(int sampleRate, float relativeFloor)
    {
        double binWidth = sampleRate / (double)FftSize;
        int minBin = Math.Max(2, (int)Math.Floor(60.0 / binWidth));
        int maxBin = Math.Min(_mag.Length - 2, (int)Math.Ceiling(2600.0 / binWidth));

        float maxMag = 0f;
        for (int b = minBin; b <= maxBin; b++)
        {
            if (_mag[b] > maxMag)
            {
                maxMag = _mag[b];
            }
        }

        if (maxMag < 1e-5f)
        {
            return 0;
        }

        // Quiet strings still need a visible fundamental when checking every chord tone.
        float peakFloor = maxMag * relativeFloor;
        int count = 0;

        for (int b = minBin; b <= maxBin && count < MaxPeaks; b++)
        {
            float m = _mag[b];
            if (m < peakFloor)
            {
                continue;
            }

            if (m > _mag[b - 1] && m >= _mag[b + 1])
            {
                // Parabolic interpolation on log-magnitude for accurate peak frequency.
                float y0 = MathF.Log(_mag[b - 1] + 1e-9f);
                float y1 = MathF.Log(m + 1e-9f);
                float y2 = MathF.Log(_mag[b + 1] + 1e-9f);
                float denom = (y0 - 2f * y1 + y2);
                float delta = MathF.Abs(denom) > 1e-9f ? Math.Clamp(0.5f * (y0 - y2) / denom, -0.5f, 0.5f) : 0f;

                _peakHz[count] = (float)((b + delta) * binWidth);
                _peakAmp[count] = m;
                count++;
            }
        }

        return count;
    }

    private float MatchPeak(int midi, int harmonic, int peakCount, float centsTol, Span<bool> peakExplained)
    {
        double targetHz = MusicTheory.MidiToHz(midi) * harmonic;
        return MarkFrequencyExplained(targetHz, peakCount, centsTol, peakExplained);
    }

    private float MarkFrequencyExplained(double targetHz, int peakCount, float centsTol, Span<bool> peakExplained)
    {
        if (targetHz < 50.0 || targetHz > 2500.0)
        {
            return 0f;
        }

        float bestAmp = 0f;
        for (int p = 0; p < peakCount; p++)
        {
            double cents = Math.Abs(MusicTheory.CentsDifference(_peakHz[p], targetHz));
            if (cents <= centsTol)
            {
                peakExplained[p] = true;
                if (_peakAmp[p] > bestAmp)
                {
                    bestAmp = _peakAmp[p];
                }
            }
        }

        return bestAmp;
    }
}
