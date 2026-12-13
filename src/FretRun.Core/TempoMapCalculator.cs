// SPDX-License-Identifier: GPL-3.0-or-later

namespace FretRun.Core;

/// <summary>
/// Converts musical tick positions to wall-clock seconds using a piece-wise tempo map.
/// Default PPQ matches AlphaTab (960 ticks per quarter note).
/// </summary>
public sealed class TempoMapCalculator
{
    public const int DefaultPpq = 960;

    private readonly List<TempoSegment> _segments = [];
    private readonly int _ppq;

    private readonly record struct TempoSegment(int StartTick, double StartSec, double Bpm, int Numerator, int Denominator);

    public TempoMapCalculator(IEnumerable<(int Tick, double Bpm, int Numerator, int Denominator)> tempoChanges, int ppq = DefaultPpq)
    {
        _ppq = ppq > 0 ? ppq : DefaultPpq;

        var ordered = tempoChanges
            .OrderBy(t => t.Tick)
            .ToList();

        if (ordered.Count == 0 || ordered[0].Tick > 0)
        {
            ordered.Insert(0, (0, 120.0, 4, 4));
        }

        double curSec = 0.0;
        int curTick = 0;
        double curBpm = Math.Max(20.0, ordered[0].Bpm);

        // Collapse multiple entries on the same tick (keep the last one).
        for (int i = 0; i < ordered.Count; i++)
        {
            var item = ordered[i];
            if (i + 1 < ordered.Count && ordered[i + 1].Tick == item.Tick)
            {
                continue;
            }

            if (item.Tick > curTick)
            {
                curSec += TicksToSecondsDelta(item.Tick - curTick, curBpm, _ppq);
                curTick = item.Tick;
            }

            curBpm = Math.Clamp(item.Bpm, 20.0, 400.0);
            _segments.Add(new TempoSegment(
                item.Tick,
                curSec,
                curBpm,
                item.Numerator > 0 ? item.Numerator : 4,
                item.Denominator > 0 ? item.Denominator : 4));
        }
    }

    public double TickToSeconds(int tick)
    {
        if (tick <= 0 || _segments.Count == 0)
        {
            return 0.0;
        }

        int segIndex = 0;
        for (int i = _segments.Count - 1; i >= 0; i--)
        {
            if (_segments[i].StartTick <= tick)
            {
                segIndex = i;
                break;
            }
        }

        var seg = _segments[segIndex];
        return seg.StartSec + TicksToSecondsDelta(tick - seg.StartTick, seg.Bpm, _ppq);
    }

    public double DurationTicksToSeconds(int startTick, int durationTicks)
    {
        if (durationTicks <= 0)
        {
            return 0.0;
        }

        return Math.Max(0.0, TickToSeconds(startTick + durationTicks) - TickToSeconds(startTick));
    }

    public IReadOnlyList<TempoPoint> ToTempoPoints()
    {
        var result = new List<TempoPoint>(_segments.Count);
        foreach (var s in _segments)
        {
            result.Add(new TempoPoint(s.StartSec, s.Bpm, s.Numerator, s.Denominator, s.StartTick));
        }

        return result;
    }

    private static double TicksToSecondsDelta(int deltaTicks, double bpm, int ppq) =>
        (deltaTicks / (double)ppq) * (60.0 / bpm);
}
