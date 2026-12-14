// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Platform;
using SkiaSharp;

namespace FretRun.App.Controls;

internal enum Material { Tolex, Weave, Aluminium, Felt }

/// <summary>Shared lighting, surfaces and hardware for the studio's Skia controls.</summary>
internal sealed class StudioPaint(SKCanvas canvas) : IDisposable
{
    private readonly SKPaint _paint = new() { IsAntialias = true };
    private static readonly Lazy<SKShader[]> Materials = new(LoadMaterials);
    private static readonly SKTypeface Bold = SKTypeface.FromFamilyName("Arial", SKFontStyle.Bold);
    private static readonly SKTypeface Script = SKTypeface.FromFamilyName("Georgia", SKFontStyle.BoldItalic);
    private static readonly SKTypeface Heavy = SKTypeface.FromFamilyName("Arial Black", SKFontStyle.BoldItalic);

    public void Dispose() => _paint.Dispose();

    // Each quadrant is tiled separately. Inset the sampling area to exclude the seams.
    private static SKShader[] LoadMaterials()
    {
        using var stream = AssetLoader.Open(new Uri("avares://FretRun.App/Assets/StudioMaterials.png"));
        using var atlas = SKBitmap.Decode(stream);
        int w = atlas.Width / 2, h = atlas.Height / 2;
        int[] sizes = [130, 79, 320, 212];
        var result = new SKShader[sizes.Length];
        for (int i = 0; i < sizes.Length; i++)
        {
            int x = i % 2 * w, y = i / 2 * h;
            using var quadrant = new SKBitmap();
            atlas.ExtractSubset(quadrant, new SKRectI(x + 8, y + 8, x + w - 8, y + h - 8));
            using var scaled = quadrant.Resize(new SKImageInfo(sizes[i], sizes[i]),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            result[i] = scaled.ToShader(SKShaderTileMode.Mirror, SKShaderTileMode.Mirror);
        }
        return result;
    }

    private SKPaint Ink(uint color, float stroke = 0, SKShader? shader = null)
    {
        _paint.Color = new SKColor(color);
        _paint.Shader = shader;
        _paint.Style = stroke > 0 ? SKPaintStyle.Stroke : SKPaintStyle.Fill;
        _paint.StrokeWidth = stroke;
        return _paint;
    }

    public void Box(float x, float y, float w, float h, float radius, uint color, float stroke = 0) =>
        canvas.DrawRoundRect(new SKRect(x, y, x + w, y + h), radius, radius, Ink(color, stroke));

    public void Disc(float x, float y, float r, uint color, float stroke = 0) =>
        canvas.DrawCircle(x, y, r, Ink(color, stroke));

    public void Line(float x, float y, float x2, float y2, uint color, float width = 1) =>
        canvas.DrawLine(x, y, x2, y2, Ink(color, width));

    public void Texture(float x, float y, float w, float h, float radius, Material material, byte opacity)
    {
        var paint = Ink(((uint)opacity << 24) | 0xFFFFFF, 0, Materials.Value[(int)material]);
        canvas.DrawRoundRect(new SKRect(x, y, x + w, y + h), radius, radius, paint);
    }

    public void Shade(float x, float y, float w, float h, float radius, params uint[] colors)
    {
        using var shader = SKShader.CreateLinearGradient(new SKPoint(x, y), new SKPoint(x, y + h),
            Array.ConvertAll(colors, c => new SKColor(c)), SKShaderTileMode.Clamp);
        canvas.DrawRoundRect(new SKRect(x, y, x + w, y + h), radius, radius, Ink(0xFFFFFFFF, shader: shader));
    }

    public void Glow(float x, float y, float r, params uint[] colors)
    {
        using var shader = SKShader.CreateRadialGradient(new SKPoint(x, y), r,
            Array.ConvertAll(colors, c => new SKColor(c)), SKShaderTileMode.Clamp);
        canvas.DrawCircle(x, y, r, Ink(0xFFFFFFFF, shader: shader));
    }

    public void Metal(float x, float y, float r, bool dark = false)
    {
        SKColor[] stops = dark
            ? [new(0xFF303033), new(0xFF161619), new(0xFF4D4C4E), new(0xFF222225), new(0xFF101012), new(0xFF656468), new(0xFF303033)]
            : [new(0xFFA3A3A1), new(0xFFFAF9F3), new(0xFF807E7B), new(0xFF444345), new(0xFFFAFAFA), new(0xFF76767A), new(0xFFEEEEEC), new(0xFFA3A3A1)];
        using var shader = SKShader.CreateSweepGradient(new SKPoint(x, y), stops);
        canvas.DrawCircle(x, y, r, Ink(0xFFFFFFFF, shader: shader));
        Disc(x, y, r, 0x66000000, 0.8f);
    }

    public void Text(string text, float x, float baseline, float size, uint color, bool script = false, bool heavy = false)
    {
        using var font = new SKFont(script ? Script : heavy ? Heavy : Bold, size);
        canvas.DrawText(text, x, baseline, SKTextAlign.Center, font, Ink(color));
    }

    public void Screw(float x, float y)
    {
        Disc(x, y + 0.7f, 4.1f, 0xB0000000);
        Metal(x, y, 3.5f);
        Line(x - 1.6f, y - 1.6f, x + 1.6f, y + 1.6f, 0xEB121212, 1.3f);
        Line(x + 1.6f, y - 1.6f, x - 1.6f, y + 1.6f, 0xEB121212, 1.3f);
    }

    public void Lamp(float x, float y, float r, bool enabled)
    {
        Disc(x, y + 1, r + 2, 0xAD050302);
        Metal(x, y, r + 1);
        Disc(x, y, r, 0xFF321310);
        if (enabled)
        {
            Glow(x, y, r * 3.6f, 0xFFFF5009, 0x5BFF4003, 0x00FF3300);
            Glow(x, y, r, 0xFFFFFFDC, 0xFFFFAD27, 0xFFFA3609);
        }
        Disc(x - r * .3f, y - r * .36f, r * .23f, enabled ? 0xFFFFFFFF : 0x66FFFFFF);
    }
}
