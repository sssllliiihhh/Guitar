// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;

namespace FretRun.Synth;

/// <summary>Independent string voices. The chart controls attacks and releases, while
/// each recording advances in real seconds, even when practice speed changes.</summary>
public sealed class DemoGuitarTrack
{
    private readonly record struct Pluck(
        double Start, double End, ElectricGuitarBank.Take Take, double Step, float Gain,
        double Attack, double Damping, float Filter, double Bend, double Slide, bool Vibrato, bool FirstBeat);

    private readonly StringVoice[] _strings;
    private readonly int _rate;
    private double _expectedTime = double.NaN;

    public DemoGuitarTrack(IReadOnlyList<ChartEvent> events, int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        _rate = sampleRate;
        var strings = new Dictionary<int, List<Pluck>>();
        var variations = new Dictionary<int, int>();
        var rng = new Random(42);
        for (int i = 0; i < events.Count; i++)
        {
            var ev = events[i];
            if (ev.Notes.Length == 0) continue;
            double gap = i + 1 < events.Count ? events[i + 1].TimeSec - ev.TimeSec : double.PositiveInfinity;
            bool upstroke = ev.IsChord && i > 0 && (i & 1) == 1 && ev.TimeSec - events[i - 1].TimeSec < .42;
            double strum = Math.Min(.003 + .002 * rng.NextDouble(), gap * .24 / ev.Notes.Length);
            for (int n = 0; n < ev.Notes.Length; n++)
            {
                var note = ev.Notes[n];
                if (!strings.TryGetValue(note.StringIndex, out var line))
                    strings[note.StringIndex] = line = [];
                double start = ev.TimeSec + (upstroke ? ev.Notes.Length - 1 - n : n) * strum;
                double length = note.DurationSec > 0 ? note.DurationSec : ev.DurationSec;
                double end = ev.TimeSec + Math.Max(.08, length);
                // Leave room for the next pick. Longer notes may ring across other strings.
                if (gap > 0 && length <= gap + .001)
                    end = Math.Min(end, ev.TimeSec + gap - Math.Min(.024, gap * .05));
                if (line.Count > 0 && line[^1].End > start)
                    line[^1] = line[^1] with { End = start };

                int variation = variations.GetValueOrDefault(note.Midi);
                variations[note.Midi] = variation + 1;
                float gain = (float)((ev.IsChord ? .59 : .46) * (.94 + .09 * rng.NextDouble()) / Math.Sqrt(ev.Notes.Length));
                if (ev.BeatIndex == 0) gain *= 1.06f;
                if (upstroke) gain *= .89f;
                int nextMidi = i + 1 < events.Count
                    ? events[i + 1].Notes.FirstOrDefault(x => x.StringIndex == note.StringIndex)?.Midi ?? note.Midi
                    : note.Midi;
                line.Add(Prepare(note, start, end, nextMidi, gain, variation, upstroke));
            }
        }
        _strings = strings.Values.Select(line => new StringVoice(line.ToArray())).ToArray();
    }

    private Pluck Prepare(ChartNote note, double start, double end, int nextMidi, float gain,
        int variation, bool upstroke)
    {
        bool legato = note.HasTechnique(Technique.HammerOn) || note.HasTechnique(Technique.PullOff);
        bool mute = note.HasTechnique(Technique.PalmMute);
        bool dead = note.HasTechnique(Technique.DeadNote);
        bool harmonic = note.HasTechnique(Technique.Harmonic);
        bool soft = legato || upstroke || harmonic;
        var take = ElectricGuitarBank.Select(note.Midi, soft, variation);
        double step = ElectricGuitarBank.SampleRate / (double)_rate * Math.Pow(2, (note.Midi - take.Root) / 12.0);
        if (soft) gain *= .88f;
        if (legato) gain *= .84f;
        // A palm damps the upper partials and shortens sustain. A dead note
        // retains only the contact transient. Legato suppresses pick noise.
        double cutoff = mute ? 1350 : legato ? 2500 : 0;
        float filter = cutoff > 0 ? (float)(1 - Math.Exp(-Math.Tau * cutoff / _rate)) : 1;
        double damping = dead ? 60 : mute ? 13 : harmonic ? 1.2 : 0;
        double slide = note.HasTechnique(Technique.SlideUp) ? Math.Clamp(nextMidi - note.Midi, 1, 12)
            : note.HasTechnique(Technique.SlideDown) ? Math.Clamp(nextMidi - note.Midi, -12, -1) : 0;
        double bend = note.HasTechnique(Technique.Bend) ? (note.BendSemitones > 0 ? note.BendSemitones : 2) : 0;
        return new Pluck(start, end, take, step, gain, legato ? .017 : .0008, damping,
            filter, bend, slide, note.HasTechnique(Technique.Vibrato), note.TimeSec == 0);
    }

    public void Render(Span<float> destination, double songSeconds, double speed)
    {
        bool seek = double.IsNaN(_expectedTime) || Math.Abs(songSeconds - _expectedTime) > 1.0 / _rate;
        destination.Clear();
        foreach (var voice in _strings)
            voice.Mix(destination, songSeconds, speed, _rate, seek);
        for (int i = 0; i < destination.Length; i++)
            destination[i] = Math.Clamp(destination[i], -.95f, .95f);
        _expectedTime = songSeconds + destination.Length * speed / _rate;
    }

    private sealed class StringVoice(Pluck[] line)
    {
        private int _index;
        private double _position;
        private int _age;
        private float _filtered;

        public void Mix(Span<float> output, double start, double speed, int rate, bool seek)
        {
            double dt = speed / rate;
            if (seek)
            {
                int lo = 0, hi = line.Length;
                while (lo < hi)
                {
                    int mid = lo + (hi - lo) / 2;
                    if (line[mid].End <= start) lo = mid + 1;
                    else hi = mid;
                }
                _index = lo;
                _filtered = 0;
                _age = 0;
                if (_index == line.Length) return;
                ref readonly var hit = ref line[_index];
                _age = (int)Math.Max(0, (start - hit.Start) / dt);
                _position = _age * hit.Step;
                // Allow one analysis window of silence for the first detected attack.
                if (start == 0 && hit.FirstBeat)
                    _age = -1024;
            }

            int i = 0;
            while (i < output.Length && _index < line.Length)
            {
                ref readonly var hit = ref line[_index];
                if (start + i * dt < hit.Start)
                {
                    double skip = (hit.Start - start) / dt;
                    if (skip >= output.Length) return;
                    i = (int)Math.Ceiling(skip - 1e-7);
                }
                for (; i < output.Length; i++)
                {
                    double t = start + i * dt;
                    if (t >= hit.End) break;
                    double age = _age++ / (double)rate;
                    if (age < 0) continue;
                    float x = hit.Take.Read(_position);
                    _position += hit.Step * PitchRatio(hit, t, age);
                    _filtered += hit.Filter * (x - _filtered);
                    double attack = Math.Min(1, age / hit.Attack);
                    double release = Math.Min(1, (hit.End - t) / (.032 * speed));
                    double envelope = attack * release * release;
                    if (hit.Damping != 0) envelope *= Math.Exp(-age * hit.Damping);
                    output[i] += _filtered * hit.Gain * (float)envelope;
                }
                if (i == output.Length) return;
                _index++;
                _age = 0;
                _position = 0;
                _filtered = 0;
            }
        }

        private static double PitchRatio(in Pluck hit, double t, double age)
        {
            if (hit.Bend == 0 && hit.Slide == 0 && !hit.Vibrato) return 1;
            double progress = (t - hit.Start) / (hit.End - hit.Start);
            double semitones = hit.Bend * Math.Clamp((progress - .1) / .45, 0, 1)
                + hit.Slide * Math.Clamp((progress - .68) / .32, 0, 1);
            if (hit.Vibrato)
                semitones += .19 * Math.Clamp((age - .1) * 6, 0, 1) * Math.Sin(Math.Tau * 5.4 * age);
            return Math.Pow(2, semitones / 12);
        }
    }
}
