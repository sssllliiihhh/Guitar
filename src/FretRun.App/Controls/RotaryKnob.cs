// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace FretRun.App.Controls;

/// <summary>
/// AmpliTube-style rotary amp/pedal knob built with SkiaSharp 3.
/// Supports vertical mouse drag, mouse-wheel fine adjustment, and double-click reset.
/// </summary>
public sealed class RotaryKnob : Control
{
    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<RotaryKnob, double>(nameof(Value), 0.5, defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<double> MinimumProperty =
        AvaloniaProperty.Register<RotaryKnob, double>(nameof(Minimum), 0.0);

    public static readonly StyledProperty<double> MaximumProperty =
        AvaloniaProperty.Register<RotaryKnob, double>(nameof(Maximum), 1.0);

    public static readonly StyledProperty<double> DefaultValueProperty =
        AvaloniaProperty.Register<RotaryKnob, double>(nameof(DefaultValue), 0.5);

    public static readonly StyledProperty<string> LabelProperty =
        AvaloniaProperty.Register<RotaryKnob, string>(nameof(Label), "KNOB");

    public static readonly StyledProperty<string> ValueFormatProperty =
        AvaloniaProperty.Register<RotaryKnob, string>(nameof(ValueFormat), "P0");

    public static readonly StyledProperty<string> AccentHexProperty =
        AvaloniaProperty.Register<RotaryKnob, string>(nameof(AccentHex), "#F59E0B");

    private bool _dragging;
    private Point _dragStart;
    private double _dragStartValue;

    static RotaryKnob()
    {
        AffectsRender<RotaryKnob>(ValueProperty, MinimumProperty, MaximumProperty, LabelProperty, ValueFormatProperty, AccentHexProperty);
    }

    public RotaryKnob()
    {
        Width = 68;
        Height = 84;
        Cursor = new Cursor(StandardCursorType.SizeNorthSouth);
    }

    public double Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Minimum { get => GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public double DefaultValue { get => GetValue(DefaultValueProperty); set => SetValue(DefaultValueProperty, value); }
    public string Label { get => GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public string ValueFormat { get => GetValue(ValueFormatProperty); set => SetValue(ValueFormatProperty, value); }
    public string AccentHex { get => GetValue(AccentHexProperty); set => SetValue(AccentHexProperty, value); }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.ClickCount >= 2)
        {
            Value = Math.Clamp(DefaultValue, Minimum, Maximum);
            e.Handled = true;
            return;
        }

        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _dragging = true;
            _dragStart = e.GetPosition(this);
            _dragStartValue = Value;
            e.Pointer.Capture(this);
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging)
        {
            return;
        }

        double dy = _dragStart.Y - e.GetPosition(this).Y;
        double range = Maximum - Minimum;
        double next = _dragStartValue + (dy / 130.0) * range;
        Value = Math.Clamp(next, Minimum, Maximum);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragging)
        {
            _dragging = false;
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        double range = Maximum - Minimum;
        double step = range * 0.04 * (e.Delta.Y >= 0 ? 1.0 : -1.0);
        Value = Math.Clamp(Value + step, Minimum, Maximum);
        e.Handled = true;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = new Rect(0, 0, Bounds.Width, Bounds.Height);
        if (bounds.Width <= 4 || bounds.Height <= 4)
        {
            return;
        }

        double range = Math.Max(1e-6, Maximum - Minimum);
        double norm = Math.Clamp((Value - Minimum) / range, 0.0, 1.0);
        string formatted = ValueFormat switch
        {
            "dB" => $"{Value:F0} dB",
            "ms" => $"{Value:F0} ms",
            "Hz" => $"{Value:F1} Hz",
            "10" => $"{norm * 10.0:F1}",
            _ => $"{norm * 100.0:F0}%"
        };

        SKColor accent = SKColor.TryParse(AccentHex, out var parsed) ? parsed : new SKColor(0xF5, 0x9E, 0x0B);
        context.Custom(new KnobDrawOp(bounds, norm, Label, formatted, accent));
    }

    private sealed class KnobDrawOp(Rect bounds, double norm, string label, string valueText, SKColor accent) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => bounds.Contains(p);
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
            float cx = w * 0.5f;
            float cy = 29f;
            float outerR = Math.Min(cx - 5f, 24f);
            float knobR = outerR - 5f;

            // Background arc (270 degrees: from 135 deg to 405 deg)
            var arcRect = new SKRect(cx - outerR, cy - outerR, cx + outerR, cy + outerR);
            using var trackPaint = new SKPaint
            {
                Color = new SKColor(0x33, 0x41, 0x55),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 3.2f,
                StrokeCap = SKStrokeCap.Round,
                IsAntialias = true
            };
            canvas.DrawArc(arcRect, 135f, 270f, false, trackPaint);

            // Active value arc
            if (norm > 0.005)
            {
                using var activePaint = new SKPaint
                {
                    Color = accent,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 3.4f,
                    StrokeCap = SKStrokeCap.Round,
                    IsAntialias = true
                };
                canvas.DrawArc(arcRect, 135f, (float)(norm * 270.0), false, activePaint);
            }

            // Outer metallic bezel
            using var bodyPaint = new SKPaint
            {
                Style = SKPaintStyle.Fill,
                IsAntialias = true,
                Shader = SKShader.CreateRadialGradient(
                    new SKPoint(cx - knobR * 0.3f, cy - knobR * 0.3f),
                    knobR * 1.4f,
                    [new SKColor(0x47, 0x55, 0x69), new SKColor(0x1E, 0x29, 0x3B), new SKColor(0x09, 0x0D, 0x16)],
                    [0f, 0.55f, 1f],
                    SKShaderTileMode.Clamp)
            };
            canvas.DrawCircle(cx, cy, knobR, bodyPaint);

            using var rimPaint = new SKPaint
            {
                Color = new SKColor(0x64, 0x74, 0x8B, 180),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.2f,
                IsAntialias = true
            };
            canvas.DrawCircle(cx, cy, knobR, rimPaint);

            // Inner cap
            using var capPaint = new SKPaint
            {
                Color = new SKColor(0x11, 0x18, 0x27),
                Style = SKPaintStyle.Fill,
                IsAntialias = true
            };
            canvas.DrawCircle(cx, cy, knobR * 0.68f, capPaint);

            // Indicator pointer notch
            double angleRad = (135.0 + norm * 270.0) * Math.PI / 180.0;
            float px0 = cx + (float)(Math.Cos(angleRad) * (knobR * 0.25f));
            float py0 = cy + (float)(Math.Sin(angleRad) * (knobR * 0.25f));
            float px1 = cx + (float)(Math.Cos(angleRad) * (knobR * 0.88f));
            float py1 = cy + (float)(Math.Sin(angleRad) * (knobR * 0.88f));

            using var ptrPaint = new SKPaint
            {
                Color = accent,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 2.6f,
                StrokeCap = SKStrokeCap.Round,
                IsAntialias = true
            };
            canvas.DrawLine(px0, py0, px1, py1, ptrPaint);

            // Label & value text
            using var labelFont = new SKFont(SKTypeface.FromFamilyName("Inter", SKFontStyle.Bold), 10.5f);
            using var valFont = new SKFont(SKTypeface.FromFamilyName("Inter", SKFontStyle.Normal), 10f);
            using var labelPaint = new SKPaint { Color = new SKColor(0xE2, 0xE8, 0xF0), IsAntialias = true };
            using var valPaint = new SKPaint { Color = new SKColor(0x94, 0xA3, 0xB8), IsAntialias = true };

            canvas.DrawText(label, cx, cy + outerR + 13f, SKTextAlign.Center, labelFont, labelPaint);
            canvas.DrawText(valueText, cx, cy + outerR + 25f, SKTextAlign.Center, valFont, valPaint);

            canvas.Restore();
        }
    }
}
