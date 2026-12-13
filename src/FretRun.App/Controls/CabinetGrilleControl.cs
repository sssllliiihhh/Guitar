// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using FretRun.Core;
using SkiaSharp;

namespace FretRun.App.Controls;

/// <summary>
/// AmpliTube-style visual guitar speaker cabinet renderer (1x12, 2x12, 4x12 V30, 4x12 Modern, Acoustic).
/// Draws tolex cabinet housing, woven speaker grille cloth, speaker cones, microphone icon, and badge plate.
/// </summary>
public sealed class CabinetGrilleControl : Control
{
    public static readonly StyledProperty<CabinetModel> CabinetProperty =
        AvaloniaProperty.Register<CabinetGrilleControl, CabinetModel>(nameof(Cabinet), CabinetModel.Cab4x12Vintage30);

    static CabinetGrilleControl()
    {
        AffectsRender<CabinetGrilleControl>(CabinetProperty);
    }

    public CabinetModel Cabinet
    {
        get => GetValue(CabinetProperty);
        set => SetValue(CabinetProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = new Rect(0, 0, Bounds.Width, Bounds.Height);
        if (bounds.Width <= 10 || bounds.Height <= 10)
        {
            return;
        }

        context.Custom(new CabDrawOp(bounds, Cabinet));
    }

    private sealed class CabDrawOp(Rect bounds, CabinetModel cabinet) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => false;
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null)
            {
                return;
            }

            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;
            canvas.Save();

            float w = (float)bounds.Width;
            float h = (float)bounds.Height;

            // Tolex wooden cabinet outer frame
            var outer = new SKRect(2, 2, w - 2, h - 2);
            using var tolexPaint = new SKPaint { Color = new SKColor(0x18, 0x18, 0x1B), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var borderPaint = new SKPaint { Color = new SKColor(0x3F, 0x3F, 0x46), Style = SKPaintStyle.Stroke, StrokeWidth = 2f, IsAntialias = true };
            canvas.DrawRoundRect(outer, 10, 10, tolexPaint);
            canvas.DrawRoundRect(outer, 10, 10, borderPaint);

            // Inner woven speaker cloth grille
            var grille = new SKRect(12, 12, w - 12, h - 12);
            SKColor clothBase = cabinet switch
            {
                CabinetModel.Cab1x12Combo => new SKColor(0x27, 0x27, 0x2A),
                CabinetModel.Cab2x12Open => new SKColor(0x29, 0x25, 0x24),
                CabinetModel.Cab4x12Vintage30 => new SKColor(0x1F, 0x1B, 0x18),
                CabinetModel.Cab4x12Modern => new SKColor(0x14, 0x16, 0x1D),
                CabinetModel.DirectAcoustic => new SKColor(0x2E, 0x1F, 0x14),
                _ => new SKColor(0x1E, 0x29, 0x3B)
            };

            using var clothPaint = new SKPaint { Color = clothBase, Style = SKPaintStyle.Fill, IsAntialias = true };
            canvas.DrawRoundRect(grille, 6, 6, clothPaint);

            // Subtle woven mesh lines
            using var meshPaint = new SKPaint { Color = new SKColor(0xFF, 0xFF, 0xFF, 12), StrokeWidth = 1f };
            for (float x = grille.Left + 6; x < grille.Right; x += 6)
            {
                canvas.DrawLine(x, grille.Top, x, grille.Bottom, meshPaint);
            }

            for (float y = grille.Top + 6; y < grille.Bottom; y += 6)
            {
                canvas.DrawLine(grille.Left, y, grille.Right, y, meshPaint);
            }

            // Speaker cones behind cloth
            float gw = grille.Width;
            float gh = grille.Height;
            float cx = grille.MidX;
            float cy = grille.MidY;

            switch (cabinet)
            {
                case CabinetModel.Cab1x12Combo:
                case CabinetModel.DirectAcoustic:
                    DrawSpeakerCone(canvas, cx, cy, Math.Min(gw, gh) * 0.36f);
                    break;
                case CabinetModel.Cab2x12Open:
                    float r2 = Math.Min(gw * 0.21f, gh * 0.36f);
                    DrawSpeakerCone(canvas, cx - gw * 0.23f, cy, r2);
                    DrawSpeakerCone(canvas, cx + gw * 0.23f, cy, r2);
                    break;
                case CabinetModel.Cab4x12Vintage30:
                case CabinetModel.Cab4x12Modern:
                    float r4 = Math.Min(gw * 0.19f, gh * 0.21f);
                    DrawSpeakerCone(canvas, cx - gw * 0.21f, cy - gh * 0.22f, r4);
                    DrawSpeakerCone(canvas, cx + gw * 0.21f, cy - gh * 0.22f, r4);
                    DrawSpeakerCone(canvas, cx - gw * 0.21f, cy + gh * 0.22f, r4);
                    DrawSpeakerCone(canvas, cx + gw * 0.21f, cy + gh * 0.22f, r4);
                    break;
            }

            // Gold piping border around grille
            SKColor pipeColor = cabinet == CabinetModel.Cab4x12Modern
                ? new SKColor(0x38, 0xBD, 0xF8, 160)
                : new SKColor(0xD9, 0x77, 0x06, 175);
            using var pipePaint = new SKPaint { Color = pipeColor, Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f, IsAntialias = true };
            canvas.DrawRoundRect(grille, 6, 6, pipePaint);

            // Classic center metallic badge plate
            string badgeText = cabinet switch
            {
                CabinetModel.Cab1x12Combo => "TWIN 1x12",
                CabinetModel.Cab2x12Open => "OPEN 2x12",
                CabinetModel.Cab4x12Vintage30 => "VINTAGE 4x12",
                CabinetModel.Cab4x12Modern => "MODERN 4x12",
                CabinetModel.DirectAcoustic => "ACOUSTIC",
                _ => "BYPASS"
            };

            var plateRect = new SKRect(cx - 52, grille.Top + 8, cx + 52, grille.Top + 26);
            using var plateBg = new SKPaint { Color = new SKColor(0x0B, 0x0F, 0x19, 230), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var plateStroke = new SKPaint { Color = pipeColor, Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f, IsAntialias = true };
            canvas.DrawRoundRect(plateRect, 4, 4, plateBg);
            canvas.DrawRoundRect(plateRect, 4, 4, plateStroke);

            using var badgeFont = new SKFont(SKTypeface.FromFamilyName("Inter", SKFontStyle.Bold), 10.5f);
            using var badgePaint = new SKPaint { Color = new SKColor(0xF8, 0xFA, 0xFC), IsAntialias = true };
            canvas.DrawText(badgeText, cx, plateRect.MidY + 3.5f, SKTextAlign.Center, badgeFont, badgePaint);

            canvas.Restore();
        }

        private static void DrawSpeakerCone(SKCanvas canvas, float cx, float cy, float r)
        {
            using var outerRing = new SKPaint { Color = new SKColor(0x09, 0x09, 0x0B, 175), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var conePaint = new SKPaint
            {
                Style = SKPaintStyle.Fill,
                IsAntialias = true,
                Shader = SKShader.CreateRadialGradient(
                    new SKPoint(cx, cy),
                    r,
                    [new SKColor(0x27, 0x27, 0x2A, 150), new SKColor(0x0F, 0x11, 0x16, 200)],
                    [0.25f, 1f],
                    SKShaderTileMode.Clamp)
            };
            using var dustCap = new SKPaint { Color = new SKColor(0x18, 0x18, 0x1B, 220), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var rim = new SKPaint { Color = new SKColor(0x52, 0x52, 0x5B, 90), Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, IsAntialias = true };

            canvas.DrawCircle(cx, cy, r, outerRing);
            canvas.DrawCircle(cx, cy, r * 0.90f, conePaint);
            canvas.DrawCircle(cx, cy, r * 0.30f, dustCap);
            canvas.DrawCircle(cx, cy, r * 0.90f, rim);
        }
    }
}
