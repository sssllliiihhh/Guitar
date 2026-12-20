// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;

namespace FretRun.Dsp;

public readonly record struct ExerciseAttempt(bool Correct, int HeardMidi, int MatchedNotes);

/// <summary>Evaluate each pick or strum once, independently of a song clock.</summary>
public sealed class ExerciseDetector(int sampleRate)
{
    private readonly GuitarDspPipeline _pipeline = new(sampleRate);
    private long _position;
    private long _nextAttack;
    private long _candidate = -1;
    private long _checkAt;
    private long _finalCheck;
    private int[]? _pending;

    public int HopSize => _pipeline.HopSize;

    public ExerciseAttempt? ProcessHop(ReadOnlySpan<float> hop, int[] expected)
    {
        _pipeline.ProcessHop(hop, _position, out bool attack, out var onset, out _, out _, acceptSoftAttacks: true);
        _position += HopSize;
        if (attack && _candidate < 0 && onset.SamplePos >= _nextAttack)
        {
            _candidate = onset.SamplePos;
            _pending = expected;
        }
        if (_candidate >= 0)
        {
            // Reject spectral changes in a sustained chord unless there is a fresh attack.
            if (_position - _candidate < sampleRate / 50) return null;
            long start = _candidate;
            _candidate = -1;
            if (!_pipeline.HasNewAttack(start))
            {
                _pending = null;
                return null;
            }
            // The strings in one strum arrive at different times. Wait for the highest
            // strings and ignore secondary attacks until the whole gesture is over.
            _checkAt = start + sampleRate * (expected.Length > 1 ? 145 : 80) / 1000;
            _finalCheck = start + sampleRate * 235 / 1000;
            _nextAttack = start + sampleRate * (expected.Length > 1 ? 245 : 200) / 1000;
        }

        if (_pending is null || _position < _checkAt) return null;
        var target = _pending;
        _pending = null;
        if (target != expected || _pipeline.LastRms < .001f) return null;

        if (expected.Length == 1)
        {
            var pitch = _pipeline.EstimateRecentPitch(Math.Min(4096, sampleRate / 16));
            if (pitch.Hz <= 0 || pitch.Confidence < .65f) return null;
            int midi = (int)Math.Round(MusicTheory.HzToMidi(pitch.Hz));
            return new(midi == expected[0], midi, 0);
        }

        var result = _pipeline.VerifyRecentChord(expected,
            new ChordVerifyOptions(MinSignalRms: .003f, WrongStringThreshold: .5f, RequirePitchClasses: true), 4096);
        // In a slow stroke the treble strings may only start ringing after the first window.
        if (!result.IsMatch && _position < _finalCheck)
        {
            _pending = target;
            _checkAt = Math.Min(_finalCheck, _position + sampleRate / 25);
            return null;
        }
        return new(result.IsMatch, 0, result.MatchedNotes);
    }
}
