// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;

namespace FretRun.Synth;

/// <summary>Bridge pickup DI takes. Loaded once on the session setup thread.</summary>
internal static class ElectricGuitarBank
{
    public const int SampleRate = 24000;
    internal sealed record Take(int Root, bool Soft, short[] Pcm)
    {
        // Four-point interpolation keeps the pick transient clear when transposing.
        public float Read(double position)
        {
            int i = (int)position;
            if (i >= Pcm.Length - 2) return 0;
            float t = (float)(position - i);
            float a = Pcm[Math.Max(0, i - 1)], b = Pcm[i], c = Pcm[i + 1], d = Pcm[i + 2];
            return (b + .5f * t * (c - a + t * (2*a - 5*b + 4*c - d + t * (3*(b - c) + d - a)))) / 32768f;
        }
    }

    private static readonly Take[][] Groups = Load();

    private static Take[][] Load()
    {
        using var stream = typeof(ElectricGuitarBank).Assembly.GetManifestResourceStream("FretRun.Synth.Bridge.pcm")
            ?? throw new InvalidDataException("Missing electric guitar sample bank.");
        using var reader = new BinaryReader(stream);
        var takes = new List<Take>();
        while (stream.Position < stream.Length)
        {
            int root = reader.ReadByte();
            bool soft = reader.ReadBoolean();
            var pcm = new short[reader.ReadInt32()];
            stream.ReadExactly(MemoryMarshal.AsBytes(pcm.AsSpan()));
            takes.Add(new Take(root, soft, pcm));
        }
        return takes.GroupBy(t => (t.Root, t.Soft)).Select(g => g.ToArray()).ToArray();
    }

    public static Take Select(int midi, bool soft, int variation)
    {
        // Prefer the closest recorded pitch, then the requested velocity layer.
        var group = Groups.MinBy(g => 2 * Math.Abs(g[0].Root - midi) + (g[0].Soft == soft ? 0 : 1))!;
        return group[variation % group.Length];
    }
}
