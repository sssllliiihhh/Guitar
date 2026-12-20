// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using MeltySynth;

namespace FretRun.Synth;

/// <summary>Compact GM fallback with synthesized timbres for each instrument family and a drum kit.</summary>
internal static class DefaultSoundFont
{
    public static SoundFont Instance => Bank.Value;

    private static readonly Lazy<SoundFont> Bank = new(Create);

    private const int Cycle = 100;
    private const int SampleRate = 26163;
    private const int RootKey = 60;
    private const ushort KeyRange = 43, Attack = 34, Decay = 36, Sustain = 37,
        Release = 38, Instrument = 41, Sample = 53, Loop = 54, ScaleTuning = 56;

    private static SoundFont Create()
    {
        Tone[] tones =
        [
            new("Keys", [1, .34, .19, .09], -11600, -700, 190),
            new("Mallet", [1, 0, .24, 0, .08], -11700, -1600, 360),
            new("Organ", [1, .32, .42, .13, .11], -6500, 0, 0),
            new("Guitar", [1, .46, .32, .18, .10, .07], -11700, -1150, 180),
            new("Bass", [1, .28, .12, .06], -10500, -450, 110),
            new("Strings", [1, .48, .29, .21, .16, .12], -3800, 0, 0),
            new("Ensemble", [1, .31, .17, .08, .11], -3500, 0, 0),
            new("Brass", [1, .67, .42, .31, .22, .17], -6900, 0, 0),
            new("Reed", [1, .14, .50, .09, .26, .07, .16], -6500, 0, 0),
            new("Pipe", [1, .11, .13, .04], -6800, 0, 0),
            new("Lead", [1, .59, .39, .28, .21, .15, .12], -10500, 0, 0),
            new("Pad", [1, .18, .29, .06, .12], -2350, 0, 0),
            new("FX", [1, .18, 0, .43, .06, .21], -4100, -100, 120),
            new("World", [1, .12, .36, .12, .23, .14], -10600, -1200, 180),
            new("Percussive", [1, 0, .18, .31, 0, .16], -11700, -2150, 360),
            new("Effects", [1, .28, .09, .17, .33], -4300, -300, 150)
        ];

        string[] drumNames = ["Kick", "Snare", "Tom", "Hi-hat", "Cymbal"];
        int[] drumForKey = [0, 0, 1, 1, 1, 1, 2, 3, 2, 3, 2, 3, 2, 2, 4, 2, 4, 4, 4, 4];
        var samples = new List<(string Name, int Start, int End)>();
        var zones = new List<(ushort Generator, ushort Value)[]>();
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);

        Chunk("RIFF", () =>
        {
            FourCc("sfbk");
            List("INFO", () =>
            {
                Chunk("ifil", () => { writer.Write((ushort)2); writer.Write((ushort)1); });
                Chunk("isng", () => FourCc("EMU8000\0"));
                Chunk("INAM", () => FourCc("FretRun General MIDI\0\0"));
            });
            List("sdta", () => Chunk("smpl", () => WriteSamples()));
            List("pdta", () => WritePresets());
        });
        stream.Position = 0;
        return new SoundFont(stream);

        void WriteSamples()
        {
            long start = stream.Position;
            foreach (var tone in tones)
            {
                double peak = tone.Harmonics.Sum();
                short[] cycle = Enumerable.Range(0, Cycle).Select(i =>
                {
                    double phase = i * Math.Tau / Cycle;
                    double value = tone.Harmonics.Select((gain, harmonic) => gain * Math.Sin((harmonic + 1) * phase)).Sum();
                    return (short)(18000 * value / peak);
                }).ToArray();
                AddSample(tone.Name, 12 * Cycle, i => cycle[i % Cycle], start);
                zones.Add([(Attack, (ushort)tone.Attack), (Decay, (ushort)tone.Decay), (Sustain, (ushort)tone.Sustain),
                    (Release, unchecked((ushort)-2500)), (Loop, 1), (Sample, (ushort)(samples.Count - 1))]);
            }

            var noise = new Random(463);
            for (int drum = 0; drum < drumNames.Length; drum++)
            {
                double phase = 0;
                double smoothedNoise = 0;
                double filteredNoise = 0;
                double lowNoise = 0;
                int length = SampleRate / 2;
                AddSample(drumNames[drum], length, i =>
                {
                    double time = i / (double)SampleRate;
                    double white = 2 * noise.NextDouble() - 1;
                    smoothedNoise += .48 * (white - smoothedNoise);
                    filteredNoise += .48 * (smoothedNoise - filteredNoise);
                    lowNoise += .09 * (filteredNoise - lowNoise);
                    double brightNoise = 1.65 * (filteredNoise - lowNoise);
                    phase += Math.Tau * (drum == 0 ? 44 + 100 * Math.Exp(-35 * time) : 95 + 95 * Math.Exp(-25 * time)) / SampleRate;
                    double sine = Math.Sin(phase);
                    double value = drum switch
                    {
                        0 => sine * Math.Exp(-15 * time),
                        1 => .82 * brightNoise * Math.Exp(-23 * time) + .18 * sine * Math.Exp(-35 * time),
                        2 => sine * Math.Exp(-13 * time),
                        3 => brightNoise * Math.Exp(-45 * time),
                        _ => brightNoise * Math.Exp(-10 * time)
                    };
                    double fadeIn = Math.Min(1, time / .0015);
                    double fadeOut = Math.Min(1, (length - 1 - i) / (SampleRate * .015));
                    return (short)(21000 * value * fadeIn * fadeOut);
                }, start);
            }

            for (int key = 35; key <= 81; key++)
            {
                int drum = key < 35 + drumForKey.Length ? drumForKey[key - 35] : key <= 60 ? 2 : 4;
                zones.Add([(KeyRange, (ushort)(key | (key << 8))), (Release, unchecked((ushort)-3200)),
                    (ScaleTuning, 0), (Sample, (ushort)(tones.Length + drum))]);
            }
        }

        void AddSample(string name, int length, Func<int, short> sampleAt, long start)
        {
            int position = (int)((stream.Position - start) / sizeof(short));
            for (int i = 0; i < length; i++) writer.Write(sampleAt(i));
            samples.Add((name, position, position + length));
            writer.Write(new byte[46 * sizeof(short)]);
        }

        void WritePresets()
        {
            Chunk("phdr", () =>
            {
                for (int i = 0; i < 128; i++) WritePreset(tones[i / 8].Name, i, 0, i);
                WritePreset("Standard kit", 0, 128, 128);
                WritePreset("EOP", 0, 0, 129);
            });
            Chunk("pbag", () => { for (ushort i = 0; i <= 129; i++) Words(i, 0); });
            Chunk("pmod", () => writer.Write(new byte[10]));
            Chunk("pgen", () =>
            {
                for (ushort i = 0; i < 129; i++) Words(Instrument, (ushort)(i / 8));
                Words(0, 0);
            });
            Chunk("inst", () =>
            {
                for (ushort i = 0; i < tones.Length; i++) { Name(tones[i].Name); writer.Write(i); }
                Name("Kit"); writer.Write((ushort)tones.Length);
                Name("EOI"); writer.Write((ushort)zones.Count);
            });
            Chunk("ibag", () =>
            {
                ushort index = 0;
                foreach (var zone in zones) { Words(index, 0); index += (ushort)zone.Length; }
                Words(index, 0);
            });
            Chunk("imod", () => writer.Write(new byte[10]));
            Chunk("igen", () =>
            {
                foreach (var zone in zones)
                    foreach (var (generator, value) in zone)
                        Words(generator, value);
                Words(0, 0);
            });
            Chunk("shdr", () =>
            {
                foreach (var (name, start, end) in samples)
                {
                    Name(name);
                    writer.Write(start); writer.Write(end);
                    writer.Write(start + Cycle); writer.Write(end - Cycle);
                    writer.Write(SampleRate); writer.Write((byte)RootKey); writer.Write((byte)0);
                    Words(0, 1);
                }
                Name("EOS");
                writer.Write(new byte[26]);
            });
        }

        void WritePreset(string name, int program, int bank, int zone)
        {
            Name(name);
            Words((ushort)program, (ushort)bank, (ushort)zone);
            writer.Write(new byte[12]);
        }

        void Name(string name)
        {
            byte[] field = new byte[20];
            Encoding.ASCII.GetBytes(name, field);
            writer.Write(field);
        }

        void Words(params ushort[] values) { foreach (ushort value in values) writer.Write(value); }
        void FourCc(string text) => writer.Write(Encoding.ASCII.GetBytes(text));
        void List(string type, Action data) => Chunk("LIST", () => { FourCc(type); data(); });
        void Chunk(string type, Action data)
        {
            FourCc(type);
            long sizeField = stream.Position;
            writer.Write(0);
            data();
            long end = stream.Position;
            int size = (int)(end - sizeField - sizeof(int));
            stream.Position = sizeField;
            writer.Write(size);
            stream.Position = end;
            if ((size & 1) != 0) writer.Write((byte)0);
        }
    }

    private sealed record Tone(string Name, double[] Harmonics, int Attack, int Decay, int Sustain);
}
