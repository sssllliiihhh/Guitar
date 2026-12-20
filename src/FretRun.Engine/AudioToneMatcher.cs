// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;
using FretRun.Dsp;
using FretRun.Synth;

namespace FretRun.Engine;

public sealed record AudioToneMatch(GuitarTonePreset Adjusted, GuitarTonePreset[] ClosestPresets);

/// <summary>Compares a short mono mix with the same DI phrase played through each factory rig.</summary>
public static class AudioToneMatcher
{
    private const int ReferenceRate = 48000;
    private static readonly Lazy<float[]> Phrase = new(BuildPhrase);
    private static readonly Lazy<Dictionary<GuitarTonePreset, Profile>> References = new(() =>
        TonePresetLibrary.All.ToDictionary(p => p, new RigEvaluator().Evaluate));

    public static AudioToneMatch? Match(ReadOnlySpan<float> samples, int sampleRate, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (Measure(samples, sampleRate) is not { } target) return null;
        var closest = References.Value.OrderBy(pair => target.Distance(pair.Value))
            .Take(3).Select(pair => pair.Key).ToArray();
        return new(Adjust(target, closest[0], token), closest);
    }

    // Bounded coordinate search. Evaluate both directions from the same starting point,
    // retaining a change only if the rendered rig is closer to the target.
    private static GuitarTonePreset Adjust(Profile target, GuitarTonePreset basis, CancellationToken token)
    {
        var evaluator = new RigEvaluator();
        var best = basis;
        double distance = target.Distance(References.Value[basis]);

        void TrySetting(GuitarTonePreset candidate)
        {
            token.ThrowIfCancellationRequested();
            double score = target.Distance(evaluator.Evaluate(candidate));
            if (score + .05 >= distance) return;
            best = candidate;
            distance = score;
        }

        void Dial(float value, float step, Func<float, GuitarTonePreset> change, float max = 1)
        {
            var down = change(Math.Max(0, value - step));
            var up = change(Math.Min(max, value + step));
            TrySetting(down);
            TrySetting(up);
        }

        if (basis.Amp != AmpModel.AcousticPreamp)
        {
            foreach (var cabinet in new[] { CabinetModel.Cab1x12Combo, CabinetModel.Cab2x12Open,
                         CabinetModel.Cab4x12Vintage30, CabinetModel.Cab4x12Modern })
                if (cabinet != basis.Cabinet) TrySetting(basis with { Cabinet = cabinet });
        }

        // Factory presets expose their pedal controls through GetPedalboard().
        // Leave master volume, gate threshold and pedal output level alone.
        Dial(best.AmpGain, .15f, v => best with { AmpGain = v });
        if (best.Pedal != PedalType.None)
        {
            Dial(best.PedalDrive, .15f, v => best with { PedalDrive = v });
            Dial(best.PedalTone, .12f, v => best with { PedalTone = v });
        }
        Dial(best.Bass, .18f, v => best with { Bass = v });
        Dial(best.Mid, .16f, v => best with { Mid = v });
        Dial(best.Treble, .16f, v => best with { Treble = v });
        Dial(best.Presence, .15f, v => best with { Presence = v });
        if (best.CompEnabled) Dial(best.CompAmount, .15f, v => best with { CompAmount = v });
        if (best.Modulation != ModulationType.None) Dial(best.ModMix, .1f, v => best with { ModMix = v });
        if (best.DelayEnabled) Dial(best.DelayMix, .07f, v => best with { DelayMix = v }, .6f);
        if (best.ReverbEnabled) Dial(best.ReverbMix, .08f, v => best with { ReverbMix = v }, .7f);
        return best;
    }

    private readonly record struct Profile(double Mid, double Presence, double Treble, double Rolloff, double Density, double Dynamics)
    {
        public double Distance(Profile other) =>
            Math.Abs(Mid - other.Mid) + Math.Abs(Presence - other.Presence) + Math.Abs(Treble - other.Treble)
            + Math.Abs(Rolloff - other.Rolloff) + 2 * Math.Abs(Density - other.Density) + Math.Abs(Dynamics - other.Dynamics);
    }

    private static Profile? Measure(ReadOnlySpan<float> samples, int rate)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rate, 12000);
        // Keep time/frequency resolution similar at different Windows mixer rates.
        int size = 1 << (int)Math.Round(Math.Log2(rate * .043));
        var fft = new Radix2Fft(size);
        float[] real = new float[size], imaginary = new float[size];
        var frames = new List<Profile>();
        for (int start = 0; start + size <= samples.Length; start += size)
        {
            fft.ApplyHannWindow(samples.Slice(start, size), real, imaginary);
            fft.Forward(real, imaginary);
            double low = 0, mid = 0, presence = 0, treble = 0, upper = 0, magnitude = 0;
            // Reduce the influence of the kick, bass and cymbals in a full mix.
            for (int bin = 1; bin < size / 2; bin++)
            {
                double hz = bin * (double)rate / size;
                if (hz < 110) continue;
                if (hz > 5500) break;
                double power = real[bin] * real[bin] + imaginary[bin] * imaginary[bin];
                magnitude += Math.Sqrt(power);
                if (hz < 500) low += power;
                else if (hz < 1400) mid += power;
                else if (hz < 3000) presence += power;
                else treble += power;
                if (hz >= 4200) upper += power;
            }

            double total = low + mid + presence + treble;
            double level = Db(total * 16 / (3d * size * size));
            if (!double.IsFinite(level) || level < -95) continue;
            // Squared L1/L2 ratio estimates how many bins carry appreciable energy.
            double density = Db(magnitude * magnitude / total * rate / size);
            frames.Add(new(Db(mid / total), Db(presence / total), Db(treble / total), Db(upper / Math.Max(treble, 1e-10)), density, level));
        }

        if (frames.Count(f => f.Dynamics >= -65) * size < rate) return null;
        // Medians limit the effect of individual attacks. Compare level spread, not absolute volume.
        double cutoff = frames.Max(f => f.Dynamics) - 35;
        frames.RemoveAll(f => f.Dynamics < cutoff);
        if (frames.Count * size < rate) return null;
        double[] levels = frames.Select(f => f.Dynamics).Order().ToArray();
        double Median(Func<Profile, double> select) => frames.Select(select).Order().ElementAt(frames.Count / 2);
        return new(Median(f => f.Mid), Median(f => f.Presence), Median(f => f.Treble), Median(f => f.Rolloff), Median(f => f.Density),
            levels[levels.Length * 9 / 10] - levels[levels.Length / 5]);

        static double Db(double power) => 10 * Math.Log10(Math.Max(1e-10, power));
    }

    private static float[] BuildPhrase()
    {
        // Mix single notes and power chords across the neck to sample each rig's response.
        int[][] phrase = [[40, 47, 52], [43, 50], [45, 52], [52], [55], [59], [64], [47, 54, 59]];
        var events = phrase.Select((notes, i) => new ChartEvent(i, i * .5, .5,
            notes.Select((midi, s) => new ChartNote(i * .5, .5, s, midi - 40 - s * 5, midi, [])).ToArray(),
            null, i / 4, i % 4)).ToArray();
        var dry = new float[4 * ReferenceRate];
        new DemoGuitarTrack(events, ReferenceRate).Render(dry, 0, 1);
        return dry;
    }

    private sealed class RigEvaluator
    {
        private readonly float[] _stereo = new float[Phrase.Value.Length * 2];
        private readonly float[] _mono = new float[Phrase.Value.Length];

        public Profile Evaluate(GuitarTonePreset preset)
        {
            // Fresh filter and delay state for every trial. Never touch the live audio engine.
            var amp = new GuitarAmpEngine(ReferenceRate);
            amp.SetPreset(preset);
            Array.Clear(_stereo);
            amp.ProcessAndMixStereo(Phrase.Value, _stereo);
            for (int i = 0; i < _mono.Length; i++)
                _mono[i] = .5f * (_stereo[2 * i] + _stereo[2 * i + 1]);
            return Measure(_mono, ReferenceRate) ?? throw new InvalidOperationException(preset.Name);
        }
    }
}
