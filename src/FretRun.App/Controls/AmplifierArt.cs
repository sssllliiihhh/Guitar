// SPDX-License-Identifier: GPL-3.0-or-later

using FretRun.Core;

namespace FretRun.App.Controls;

internal static class AmplifierArt
{
    private const uint Ivory = 0xFFFFF1D3;

    public static void Head(StudioPaint p, AmpModel amp)
    {
        var (title, leather, trim, panel) = amp switch
        {
            AmpModel.BluesTweed => ("TWEED   •   40", 0xFFBB8846u, 0xFFFFDA97u, 0xFF66432Au),
            AmpModel.CleanTwin => ("TWIN   •   100", 0xFF212122u, 0xFFE1E2E4u, 0xFF292C31u),
            AmpModel.AcousticPreamp => ("ACOUSTIC   •   PRE", 0xFF6C4735u, 0xFFFFDA9Du, 0xFF483128u),
            AmpModel.BritishCrunch => ("BRITISH   •   100", 0xFF272327u, 0xFFFFD791u, 0xFF775120u),
            _ => ("HIGH GAIN   •   120", 0xFF19191Au, 0xFFDBDAD9u, 0xFF232326u)
        };
        Housing(p, 692, leather, amp == AmpModel.BluesTweed);
        p.Box(19, 39, 654, 185, 6, 0xFF070708);
        p.Box(19, 39, 654, 185, 6, trim, 1.6f);
        p.Box(23, 43, 646, 78, 3, 0xFF1D1B18);
        p.Texture(23, 43, 646, 78, 3, Material.Weave, amp == AmpModel.CleanTwin ? (byte)172 : (byte)72);
        if (amp == AmpModel.ModernHighGain)
        {
            for (int x = 38; x < 656; x += 9)
                p.Shade(x, 54, 5, 54, 2, 0xFF080809, 0xFF141313, 0xFF040405);
        }
        p.Shade(22, 41, 648, 79, 3, 0xEB000000, 0x18000000, 0x02000000, 0x95000000);
        p.Box(44, 71, 125, 24, 2, 0xFF171511);
        p.Box(44, 71, 125, 24, 2, trim, 1);
        p.Text(title, 106, 87, 11, trim);
        Logo(p, 346, 94, 46, trim);

        // Anodised metal faceplate, jack and jewel light.
        p.Box(23, 120, 646, 100, 3, panel);
        p.Texture(23, 120, 646, 100, 3, Material.Aluminium, 43);
        p.Shade(23, 120, 646, 100, 3, 0xD0000000, 0x0A000000, 0x30000000, 0x88000000);
        p.Line(23, 120, 669, 120, trim, 1.4f);
        p.Line(23, 218, 669, 218, 0xAA080808, 2);
        p.Line(24, 219, 668, 219, 0x77FFFFFF);
        p.Disc(59, 167, 14, 0xFF080807);
        p.Metal(59, 166, 12);
        p.Disc(59, 166, 8, 0xFF101010);
        p.Disc(59, 166, 6, 0xFF000000);
        p.Disc(59, 166, 6, 0xFF727272, 1);
        p.Text("INPUT", 59, 200, 10, Ivory);
        p.Lamp(619, 165, 11, true);
        p.Text("POWER", 619, 200, 10, Ivory);
        foreach (int x in new[] { 32, 660 })
        {
            p.Screw(x, 131);
            p.Screw(x, 209);
        }
    }

    public static void Meter(StudioPaint p, float level)
    {
        p.Box(0, 0, 86, 48, 4, 0xFF070706);
        p.Box(1, 1, 84, 46, 3, 0xFF55524C, 1);
        p.Shade(5, 5, 76, 38, 2, 0xFF9F6327, 0xFFFFD78A, 0xFFFFE8AC, 0xFFE8A657);
        for (int i = 0; i <= 24; i++)
        {
            float a = (i - 12) * .054f;
            float r = i % 4 == 0 ? 41 : 44;
            p.Line(43 + 48 * MathF.Sin(a), 60 - 48 * MathF.Cos(a),
                43 + r * MathF.Sin(a), 60 - r * MathF.Cos(a), i > 18 ? 0xFFB11F09 : 0xFF362517);
        }
        p.Text("VU", 43, 35, 10, 0xFF492D13);
        float angle = Math.Clamp(level / 100, 0, 1) * 1.3f - .65f;
        p.Line(43 + 17 * MathF.Sin(angle), 42, 43 + 50 * MathF.Sin(angle), 60 - 50 * MathF.Cos(angle), 0xFF260D08, 1.4f);
    }

    public static void Cabinet(StudioPaint p, CabinetModel cab)
    {
        if (cab is CabinetModel.Bypass or CabinetModel.DirectAcoustic)
        {
            DirectBox(p, cab == CabinetModel.Bypass);
            return;
        }
        bool modern = cab == CabinetModel.Cab4x12Modern;
        bool combo = cab == CabinetModel.Cab1x12Combo;
        uint piping = modern || combo ? 0xFFCACBCA : 0xFFEAC588;
        Housing(p, 292, cab == CabinetModel.Cab2x12Open ? 0xFF61402B : 0xFF1C1C1D);
        p.Box(16, 35, 260, 196, 6, 0xFF080808);
        p.Box(16, 35, 260, 196, 6, piping, 2);
        if (combo)
        {
            Speaker(p, 146, 154, 70);
        }
        else if (cab == CabinetModel.Cab2x12Open)
        {
            Speaker(p, 85, 133, 59);
            Speaker(p, 207, 133, 59);
        }
        else
        {
            foreach (float x in new[] { 85f, 207f })
            {
                Speaker(p, x, 87, 46);
                Speaker(p, x, 179, 46);
            }
        }
        p.Texture(19, 38, 254, 190, 4, Material.Weave, modern ? (byte)65 : (byte)129);
        p.Shade(19, 38, 254, 190, 4, 0xCE000000, 0x14000000, 0x02000000, 0x30000000, 0xA0000000);
        if (combo)
        {
            p.Shade(18, 36, 256, 43, 3, 0xFF070707, 0xFF454649, 0xFF0B0B0B);
            p.Texture(18, 36, 256, 43, 3, Material.Aluminium, 35);
            p.Line(19, 78, 273, 78, Ivory, 2);
            p.Metal(40, 56, 9);
            p.Disc(40, 56, 6, 0xFF0A0A0A);
            p.Lamp(251, 56, 6, true);
            for (int x = 68; x <= 224; x += 8)
                p.Box(x, 45, 4, 23, 2, 0xFF0B0A0A);
            Logo(p, 86, 112, 24, Ivory);
        }
        else
        {
            Logo(p, 146, 73, 25, piping);
        }
        var badge = cab switch
        {
            CabinetModel.Cab2x12Open => "OPEN  2×12",
            CabinetModel.Cab4x12Vintage30 => "V30  4×12",
            CabinetModel.Cab4x12Modern => "PRO  4×12",
            _ => "COMBO  1×12"
        };
        p.Box(178, 195, 81, 21, 2, 0xFF191817);
        p.Box(178, 195, 81, 21, 2, piping, 1);
        p.Text(badge, 218, 209, 11, piping);
    }

    private static void DirectBox(StudioPaint p, bool bypass)
    {
        p.Shade(13, 111, 266, 119, 7, 0xFF6A6A69, 0xFF181818, 0xFF0C0C0C);
        p.Texture(15, 113, 262, 114, 6, Material.Aluminium, 28);
        p.Text(bypass ? "CAB BYPASS" : "ACOUSTIC DI", 146, 150, 19, Ivory, heavy: true);
        p.Line(32, 163, 260, 163, 0x88E9CA99);
        foreach (int x in new[] { 57, 235 })
        {
            p.Metal(x, 191, 15);
            p.Disc(x, 191, 10, 0xFF09090A);
        }
        p.Lamp(146, 191, 6, !bypass);
    }

    private static void Speaker(StudioPaint p, float x, float y, float radius)
    {
        p.Glow(x, y, radius, 0xFF080808, 0xFF181819, 0xFF49484A, 0xFF141414, 0xFF434344);
        p.Glow(x, y, radius * .32f, 0xFF424243, 0xFF040405);
        p.Disc(x, y, radius * .86f, 0xFF070707, 3);
        p.Disc(x, y, radius, 0xFF010101, 3);
    }

    private static void Logo(StudioPaint p, float x, float y, float size, uint color)
    {
        p.Text("FretRun", x + 2, y + 3, size, 0xE9000000, script: true);
        p.Text("FretRun", x, y + 1, size, 0xFF685539, script: true);
        p.Text("FretRun", x, y, size, color, script: true);
    }

    private static void Housing(StudioPaint p, int w, uint finish, bool tweed = false)
    {
        float mid = w * .5f;
        p.Shade(mid - 75, 4, 150, 24, 9, 0xFF737170, 0xFF181617, 0xFF090808);
        p.Box(mid - 59, 14, 118, 10, 4, 0xFF0D0D10);
        foreach (int x in new[] { 29, w - 80 })
        {
            p.Shade(x, 239, 51, 15, 4, 0xFF000000, 0xFF333234, 0xFF080808);
        }
        p.Box(0, 20, w, 226, 14, finish);
        p.Texture(0, 20, w, 226, 14, tweed ? Material.Weave : Material.Tolex, tweed ? (byte)110 : (byte)155);
        p.Shade(0, 20, w, 226, 14, 0x33FFFFFF, 0x00000000, 0x16000000, 0x55000000);
        p.Box(1, 21, w - 2, 224, 13, 0xFF111112, 2);
        p.Line(14, 22, w - 14, 22, 0x66FFFFFF);
        foreach (int x in new[] { w / 2 - 84, w / 2 + 58 })
            p.Shade(x, 14, 26, 7, 2, 0xFFDAD8D1, 0xFF575454, 0xFF151413);
        foreach (int x in new[] { 1, w - 28 })
        {
            foreach (int y in new[] { 21, 221 })
            {
                p.Shade(x, y, 27, 24, 7, 0xFF737476, 0xFF27282A, 0xFF111112, 0xFF3F4040);
                p.Screw(x + 13, y + 12);
            }
        }
    }
}
