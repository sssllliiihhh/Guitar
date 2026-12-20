// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;
using FretRun.Synth;

namespace FretRun.App.Services;

/// <summary>One sampled strum at a time. Only the audio thread advances the playhead.</summary>
internal sealed class ChordCuePlayer
{
    private sealed class Cue(float[] samples)
    {
        public readonly float[] Samples = samples;
        public int Position;
    }

    private volatile Cue? _cue;

    public int SampleRate { get; set; } = 48000;

    public void Play(ChartEvent strum)
    {
        var samples = new float[(int)Math.Ceiling(strum.DurationSec * SampleRate)];
        new DemoGuitarTrack([strum], SampleRate).Render(samples, 0, 1);
        _cue = new Cue(samples);
    }

    public void Stop() => _cue = null;

    public void Mix(Span<float> stereo, float volume)
    {
        var cue = _cue;
        if (cue is null) return;
        int frames = Math.Min(stereo.Length / 2, cue.Samples.Length - cue.Position);
        for (int i = 0; i < frames; i++)
        {
            float sample = cue.Samples[cue.Position++] * volume;
            stereo[2 * i] = Math.Clamp(stereo[2 * i] + sample, -.96f, .96f);
            stereo[2 * i + 1] = Math.Clamp(stereo[2 * i + 1] + sample, -.96f, .96f);
        }
    }
}
