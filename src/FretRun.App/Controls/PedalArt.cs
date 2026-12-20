// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;
using FretRun.App.ViewModels;

namespace FretRun.App.Controls;

internal static class PedalArt
{
    private const uint Cream = 0xFFFFF4DA;

    public static void Board(StudioPaint p)
    {
        p.Box(0, 0, 1024, 264, 10, 0xFF101011);
        p.Texture(0, 0, 1024, 264, 10, Material.Felt, 142);
        p.Shade(0, 0, 1024, 264, 10, 0xBF000000, 0x11000000, 0x11000000, 0x96000000);
        for (int i = 0; i < 5; i++)
        {
            float x = 108 + 202 * i;
            p.Box(x - 90, 17, 182, 239, 13, 0x96000000);
            p.Box(x - 87, 22, 176, 231, 10, 0xB8000000);
            foreach (int sign in new[] { -1, 1 })
            {
                float plug = x + sign * 94;
                p.Box(plug - 7, 124, 14, 63, 6, 0xCB000000);
                p.Shade(plug - 9, 101, 18, 19, 2, 0xFF3D3D3E, 0xFFEBE9E6, 0xFF57565A, 0xFF121214);
                p.Shade(plug - 6, 102, 12, 36, 5, 0xFF919196, 0xFF373739, 0xFF151517);
                for (int y = 137; y < 154; y += 4)
                    p.Shade(plug - 6, y, 12, 4, 1, 0xFF58595A, 0xFF111111);
                p.Line(plug - 2, 154, plug - 2, 184, 0xFF424244, 1.6f);
            }
            if (i < 4)
            {
                p.Disc(x + 101, 184, 8, 0xFF09090A, 9);
                p.Disc(x + 101, 184, 9, 0xFF343437, 1.2f);
            }
        }
    }

    public static void Enclosure(StudioPaint p, PedalModel model, bool thumbnail)
    {
        if (model == PedalModel.Empty)
        {
            p.Box(2, 2, 168, 226, 12, 0xEE181D24);
            p.Box(2, 2, 168, 226, 12, 0xFF636C76, 2);
            if (thumbnail)
            {
                p.Line(60, 84, 112, 136, 0xFFADB5C1, 6);
                p.Line(60, 136, 112, 84, 0xFFADB5C1, 6);
            }
            else
            {
                p.Line(66, 110, 106, 110, 0xFFADB5C1, 4);
                p.Line(86, 90, 86, 130, 0xFFADB5C1, 4);
            }
            return;
        }
        var option = PedalOption.Find(model);
        uint baseColor = option.Paint;
        string name = option.Print, sub = option.Subtitle;

        // Die-cast shell, bevelled edges and recessed printed face.
        p.Shade(0, 3, 172, 229, 12, 0xFF888888, 0xFF333334, 0xFF090909);
        p.Box(1, 1, 170, 229, 11, baseColor);
        p.Shade(1, 1, 170, 229, 11, 0x45FFFFFF, 0x12000000, 0x34000000, 0x9A000000);
        p.Box(3, 1, 166, 220, 10, baseColor);
        p.Texture(3, 1, 166, 220, 10, Material.Aluminium, 25);
        p.Shade(3, 1, 166, 220, 10, 0x3DFFFFFF, 0x09000000, 0x09000000, 0x40000000);
        p.Box(4, 2, 164, 218, 9, 0x4CFFFFFF, 1.5f);
        p.Line(11, 3, 161, 3, 0x55FFFFFF);
        foreach (int x in new[] { 13, 159 })
        {
            p.Screw(x, 12);
            p.Screw(x, 210);
        }

        switch (model)
        {
            case PedalModel.Dynamics:
                p.Box(12, 93, 148, 50, 4, 0xFF242931);
                p.Line(86, 148, 86, 208, 0x74FFFFFF);
                break;
            case >= PedalModel.Boost and <= PedalModel.OctaveFuzz:
                p.Box(12, 93, 148, 50, 8, 0xAA08140C);
                p.Box(15, 96, 142, 44, 6, 0xA5FFF4DA, 1);
                break;
            case >= PedalModel.Chorus and <= PedalModel.Vibrato:
                for (int n = 0; n < 5; n++)
                {
                    float Wave(float x) => 165 + n * 5 + MathF.Sin(x * .087f + n * .4f) * 10;
                    for (int x = 10; x < 162; x += 2)
                        p.Line(x, Wave(x), x + 2, Wave(x + 2), 0x87DED3FF, 1.6f);
                }
                break;
            case PedalModel.AnalogDelay or PedalModel.DigitalDelay:
                for (int i = 0; i < 4; i++)
                {
                    p.Line(7, 95 + i * 4, 134, 95 + i * 4, 0x9E121214, 2);
                    p.Line(134, 95 + i * 4, 165, 130 + i * 4, 0x9E121214, 2);
                }
                p.Box(28, 92, 116, 51, 4, baseColor);
                break;
            case PedalModel.Hall or PedalModel.Plate:
                for (int i = 0; i < 4; i++)
                    p.Disc(86, 152, 47 + i * 6, 0x72BEE8E7, 1.3f);
                break;
        }

        if (thumbnail)
        {
            int count = option.Dials.Length;
            for (int i = 0; i < count; i++)
            {
                float x = 86 + (i - (count - 1) / 2f) * 49;
                p.Metal(x, 47, 20, dark: true);
                p.Line(x, 44, x + 6, 28, Cream, 4);
            }
            p.Lamp(86, 155, 6, true);
            p.Metal(86, 188, 18);
        }

        bool script = model is (>= PedalModel.Boost and <= PedalModel.OctaveFuzz) or PedalModel.Hall or PedalModel.Plate;
        p.Text(name, 86, 120, script ? 25 : 21, 0x55000000, script, !script);
        p.Text(name, 86, 119, script ? 25 : 21, Cream, script, !script);
        if (model != PedalModel.Dynamics)
            p.Text(sub, 86, 135, 10, Cream);
        else
        {
            p.Text("GATE", 46, 136, 10, Cream);
            p.Text("COMP", 126, 136, 10, Cream);
        }
    }

    public static void Footswitch(StudioPaint p, bool enabled, float pressDepth)
    {
        p.Lamp(32, 11, 5.4f, enabled);
        p.Text(enabled ? "ON" : "OFF", 32, 28, 10, enabled ? 0xFFA8FFCF : 0xFFE1DBCF);
        p.Glow(34, 52, 26, 0xFF000000, 0xBB000000, 0x00000000);
        p.Disc(32, 53, 19, 0xFF272627);
        p.Metal(32, 52, 18);
        p.Disc(32, 52, 14, 0xFF252427);
        if (pressDepth > 0)
        {
            uint glow = (uint)(pressDepth * 220) << 24 | 0x00FFC16C;
            p.Disc(32, 52, 16, glow, 2);
        }

        float capY = 46 + 6 * pressDepth;
        float capRadius = 12 - 2 * pressDepth;
        p.Metal(32, 52, capRadius);
        p.Metal(32, capY, capRadius);
        uint shade = (uint)(pressDepth * 125) << 24;
        p.Disc(32, capY, capRadius - 1, shade);
        p.Disc(32, capY, capRadius - 2, 0xDDFFFFFF, 1);
        p.Disc(32, capY, capRadius - 4, 0x77000000, .6f);
    }
}
