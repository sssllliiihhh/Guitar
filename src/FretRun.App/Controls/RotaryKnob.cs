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

    private bool _dragging;
    private Point _dragStart;
    private double _dragStartValue;

    static RotaryKnob()
    {
        AffectsRender<RotaryKnob>(ValueProperty, MinimumProperty, MaximumProperty, LabelProperty, ValueFormatProperty, IsFocusedProperty, IsPointerOverProperty);
    }

    public RotaryKnob()
    {
        Width = 52;
        Height = 78;
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.SizeNorthSouth);
    }

    public double Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Minimum { get => GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public double DefaultValue { get => GetValue(DefaultValueProperty); set => SetValue(DefaultValueProperty, value); }
    public string Label { get => GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public string ValueFormat { get => GetValue(ValueFormatProperty); set => SetValue(ValueFormatProperty, value); }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.ClickCount >= 2)
        {
            SetCurrentValue(ValueProperty, Math.Clamp(DefaultValue, Minimum, Maximum));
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
        SetCurrentValue(ValueProperty, Math.Clamp(next, Minimum, Maximum));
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
        SetCurrentValue(ValueProperty, Math.Clamp(Value + step, Minimum, Maximum));
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _dragging = false;
        base.OnPointerCaptureLost(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        double step = (Maximum - Minimum) / 100;
        double? next = e.Key switch
        {
            Key.Up or Key.Right => Value + step,
            Key.Down or Key.Left => Value - step,
            Key.Home => Minimum,
            Key.End => Maximum,
            _ => null
        };
        if (next is null) return;
        SetCurrentValue(ValueProperty, Math.Clamp(next.Value, Minimum, Maximum));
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
            _ => $"{Value * 100.0:F0}%"
        };

        context.Custom(new KnobDrawOp(bounds, (float)norm, Label, formatted, IsFocused || IsPointerOver));
    }

    private sealed class KnobDrawOp(Rect bounds, float norm, string label, string valueText, bool highlight) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (feature is null) return;
            using var lease = feature.Lease();
            using var p = new StudioPaint(lease.SkCanvas);
            bool amp = bounds.Height > 80;
            float x = (float)bounds.Width / 2, y = amp ? 33 : 24;
            float r = amp ? 23 : 16;

            void Mark(float fraction, float start, float end, uint color, float width)
            {
                float angle = (.75f + 1.5f * fraction) * MathF.PI;
                float dx = MathF.Cos(angle), dy = MathF.Sin(angle);
                p.Line(x + dx * start, y + dy * start, x + dx * end, y + dy * end, color, width);
            }

            p.Glow(x, y + 5, r + 7, 0xFF000000, 0xDF000000, 0x00000000);
            for (int i = 0; i <= 20; i++)
                Mark(i / 20f, r + 2, r + (i % 2 == 0 ? 6 : 4), 0xEFFFFFF2, i % 2 == 0 ? 1.5f : 1);

            p.Disc(x, y + 2, r, 0xFF0C0B0A);
            p.Metal(x, y, r, true);
            for (int i = 0; i < 48; i++)
                Mark(i / 36f, r * .76f, r, 0xAA020202, 1.2f);
            p.Disc(x, y, r * .79f, 0xFF090909);
            p.Metal(x, y, r * .73f, !amp);
            if (amp)
                p.Disc(x, y, r * .64f, 0x70FFFFFF, .7f);
            Mark(norm, r * .31f, r, 0xFD050505, 4);
            Mark(norm, r * .35f, r, amp ? 0xFF17130E : 0xFFFFF6D7, 2.3f);
            if (highlight) p.Disc(x, y, r + .5f, 0xFFFFD678, 1.5f);

            float baseline = amp ? 71 : 58;
            p.Text(label, x, baseline, 10.5f, 0xFFFFF8EB);
            p.Text(valueText, x, baseline + 14, 11, highlight ? 0xFFFFE19A : 0xFFE8E8E8);
        }
    }
}
