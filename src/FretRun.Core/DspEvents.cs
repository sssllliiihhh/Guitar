// SPDX-License-Identifier: GPL-3.0-or-later

namespace FretRun.Core;

/// <summary>
/// Note attack detected by the DSP pipeline.
/// </summary>
public readonly record struct OnsetEvent(long SamplePos, float Strength, double TimeSec);

/// <summary>
/// Monophonic fundamental frequency estimate from YIN/MPM.
/// </summary>
public readonly record struct PitchEvent(long SamplePos, float Hz, float Confidence, double TimeSec);

/// <summary>
/// Time-stamped pitch trajectory sample used for bend/slide/vibrato analysis.
/// </summary>
public readonly record struct PitchFrame(double TimeSec, float Hz, float Confidence);

/// <summary>
/// Result of score-informed chord verification against expected MIDI notes.
/// </summary>
public readonly record struct ChordVerification(
    float Score,
    int MatchedNotes,
    int ExpectedNotes,
    float ForeignEnergyRatio,
    bool IsMatch);

/// <summary>
/// Live chromatic tuner reading.
/// </summary>
public readonly record struct TunerReading(
    float Hz,
    int NearestMidi,
    string NoteName,
    float Cents,
    float Confidence,
    float RmsDb,
    bool HasSignal);

/// <summary>
/// Score-informed chord verifier: tests whether expected MIDI pitches are present in a window.
/// </summary>
public interface IChordVerifier
{
    ChordVerification Verify(ReadOnlySpan<float> window, int sampleRate, ReadOnlySpan<int> expectedMidi);
}
