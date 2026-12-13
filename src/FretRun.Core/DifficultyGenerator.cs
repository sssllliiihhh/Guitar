// SPDX-License-Identifier: GPL-3.0-or-later

namespace FretRun.Core;

/// <summary>
/// Generates progressive difficulty levels (1..5) from a full guitar chart
/// and provides phrase-based dynamic difficulty adaptation (Rocksmith-style).
/// </summary>
public static class DifficultyGenerator
{
    public const int MinLevel = 1;
    public const int MaxLevel = 5;

    /// <summary>
    /// Builds a simplified event list for the requested difficulty level (1 = easiest, 5 = full chart).
    /// </summary>
    public static IReadOnlyList<ChartEvent> GenerateLevel(Song song, int level)
    {
        int clamped = Math.Clamp(level, MinLevel, MaxLevel);
        if (clamped == MaxLevel)
        {
            return song.Events;
        }

        var result = new List<ChartEvent>(song.Events.Count);
        double minSpacingSec = clamped switch
        {
            1 => 0.48,
            2 => 0.28,
            3 => 0.16,
            4 => 0.08,
            _ => 0.0
        };

        double lastKeptSec = -10.0;
        int newIndex = 0;

        foreach (var ev in song.Events)
        {
            bool isStrongBeat = ev.BeatIndex == 0 || (ev.BeatIndex % 2 == 0);
            bool keep = clamped switch
            {
                1 => isStrongBeat && (ev.TimeSec - lastKeptSec >= minSpacingSec),
                2 => (isStrongBeat || ev.TimeSec - lastKeptSec >= minSpacingSec),
                3 => ev.TimeSec - lastKeptSec >= minSpacingSec,
                4 => ev.TimeSec - lastKeptSec >= minSpacingSec,
                _ => true
            };

            if (!keep)
            {
                continue;
            }

            ChartNote[] simplifiedNotes = SimplifyNotes(ev.Notes, clamped);
            string? chordName = simplifiedNotes.Length > 1 ? ev.ChordName : null;

            result.Add(new ChartEvent(
                newIndex++,
                ev.TimeSec,
                ev.DurationSec,
                simplifiedNotes,
                chordName,
                ev.MeasureIndex,
                ev.BeatIndex,
                clamped));

            lastKeptSec = ev.TimeSec;
        }

        // Always keep at least the first note if the song is non-empty.
        if (result.Count == 0 && song.Events.Count > 0)
        {
            var first = song.Events[0];
            result.Add(first with { Index = 0, Notes = SimplifyNotes(first.Notes, clamped) });
        }

        return result;
    }

    private static ChartNote[] SimplifyNotes(ChartNote[] notes, int level)
    {
        if (notes.Length == 0)
        {
            return notes;
        }

        // Sort lowest string to highest so root note is first.
        var sorted = notes.OrderBy(n => n.StringIndex).ToArray();

        if (level <= 2)
        {
            // Single root note only, strip advanced techniques.
            var root = sorted[0];
            return [root with { Techniques = [], BendSemitones = 0f }];
        }

        if (level == 3)
        {
            // Power-chord reduction: at most 2 lowest notes, strip bends/vibrato.
            int take = Math.Min(2, sorted.Length);
            var reduced = new ChartNote[take];
            for (int i = 0; i < take; i++)
            {
                reduced[i] = sorted[i] with { Techniques = [], BendSemitones = 0f };
            }

            return reduced;
        }

        if (level == 4)
        {
            // Up to 3 notes for chords, keep slides/hammer-ons/pull-offs.
            int take = Math.Min(3, sorted.Length);
            var reduced = new ChartNote[take];
            for (int i = 0; i < take; i++)
            {
                var keptTech = sorted[i].Techniques
                    .Where(t => t is Technique.HammerOn or Technique.PullOff or Technique.SlideUp or Technique.SlideDown)
                    .ToArray();
                reduced[i] = sorted[i] with { Techniques = keptTech, BendSemitones = 0f };
            }

            return reduced;
        }

        return sorted;
    }
}

/// <summary>
/// Tracks per-section mastery and dynamically adapts difficulty level per phrase/section:
/// >= 90% accuracy levels up (+1), &lt; 65% levels down (-1).
/// </summary>
public sealed class DynamicDifficultyTracker
{
    private readonly Dictionary<string, int> _sectionLevels = new(StringComparer.OrdinalIgnoreCase);

    public DynamicDifficultyTracker(Song song, int initialLevel = 2)
    {
        int clamped = Math.Clamp(initialLevel, DifficultyGenerator.MinLevel, DifficultyGenerator.MaxLevel);
        foreach (var sec in song.Sections)
        {
            _sectionLevels[sec.Name] = clamped;
        }
    }

    public int GetSectionLevel(string sectionName) =>
        _sectionLevels.TryGetValue(sectionName, out int lvl) ? lvl : 2;

    public int UpdateSectionPerformance(string sectionName, double accuracyPercent)
    {
        int current = GetSectionLevel(sectionName);
        int next = current;

        if (accuracyPercent >= 90.0 && current < DifficultyGenerator.MaxLevel)
        {
            next = current + 1;
        }
        else if (accuracyPercent < 65.0 && current > DifficultyGenerator.MinLevel)
        {
            next = current - 1;
        }

        _sectionLevels[sectionName] = next;
        return next;
    }

    /// <summary>
    /// Builds a hybrid event list where each section uses its own current dynamic difficulty level.
    /// </summary>
    public IReadOnlyList<ChartEvent> BuildAdaptiveChart(Song song)
    {
        if (song.Sections.Count == 0)
        {
            return DifficultyGenerator.GenerateLevel(song, DifficultyGenerator.MaxLevel);
        }

        var cache = new Dictionary<int, IReadOnlyList<ChartEvent>>();
        var combined = new List<ChartEvent>();
        int idx = 0;

        foreach (var sec in song.Sections)
        {
            int lvl = GetSectionLevel(sec.Name);
            if (!cache.TryGetValue(lvl, out var levelEvents))
            {
                levelEvents = DifficultyGenerator.GenerateLevel(song, lvl);
                cache[lvl] = levelEvents;
            }

            foreach (var ev in levelEvents)
            {
                if (ev.TimeSec >= sec.StartSec - 0.001 && ev.TimeSec < sec.EndSec - 0.0001)
                {
                    combined.Add(ev with { Index = idx++ });
                }
            }
        }

        return combined;
    }
}
