// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;

namespace FretRun.Synth;

/// <summary>Offline DI render for song preview, using the same sampler as live demo playback.</summary>
public static class DemoGuitarSynth
{
    public static float[] RenderDemoPerformance(
        Song song,
        int sampleRate = 48000,
        double speed = 1.0,
        IReadOnlyList<ChartEvent>? eventsOverride = null)
    {
        speed = Math.Clamp(speed, .5, 1);
        var track = new DemoGuitarTrack(eventsOverride ?? song.Events, sampleRate);
        double seconds = Math.Max(song.DurationSec, 2.0) / speed + 1.2;
        var buffer = new float[(int)Math.Ceiling(seconds * sampleRate)];
        track.Render(buffer, 0, speed);
        return buffer;
    }
}
