// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using FretRun.Core;

namespace FretRun.App.Controls;

public enum HardwarePart { Amp, Cabinet, Pedalboard, Pedal, Thumbnail, Switch, Meter }

/// <summary>Independent render nodes keep meter updates and footswitches local to their own surfaces.</summary>
public sealed class StudioHardware : Control
{
    public static readonly StyledProperty<HardwarePart> PartProperty =
        AvaloniaProperty.Register<StudioHardware, HardwarePart>(nameof(Part));
    public static readonly StyledProperty<AmpModel> AmpProperty =
        AvaloniaProperty.Register<StudioHardware, AmpModel>(nameof(Amp));
    public static readonly StyledProperty<CabinetModel> CabinetProperty =
        AvaloniaProperty.Register<StudioHardware, CabinetModel>(nameof(Cabinet));
    public static readonly StyledProperty<PedalModel> ModelProperty =
        AvaloniaProperty.Register<StudioHardware, PedalModel>(nameof(Model));
    public static readonly StyledProperty<bool> ActiveProperty =
        AvaloniaProperty.Register<StudioHardware, bool>(nameof(Active));
    public static readonly StyledProperty<double> LevelProperty =
        AvaloniaProperty.Register<StudioHardware, double>(nameof(Level));
    public static readonly StyledProperty<double> PressDepthProperty =
        AvaloniaProperty.Register<StudioHardware, double>(nameof(PressDepth));

    static StudioHardware() => AffectsRender<StudioHardware>(PartProperty, AmpProperty,
        CabinetProperty, ModelProperty, ActiveProperty, LevelProperty, PressDepthProperty);

    public HardwarePart Part { get => GetValue(PartProperty); set => SetValue(PartProperty, value); }
    public AmpModel Amp { get => GetValue(AmpProperty); set => SetValue(AmpProperty, value); }
    public CabinetModel Cabinet { get => GetValue(CabinetProperty); set => SetValue(CabinetProperty, value); }
    public PedalModel Model { get => GetValue(ModelProperty); set => SetValue(ModelProperty, value); }
    public bool Active { get => GetValue(ActiveProperty); set => SetValue(ActiveProperty, value); }
    public double Level { get => GetValue(LevelProperty); set => SetValue(LevelProperty, value); }
    public double PressDepth { get => GetValue(PressDepthProperty); set => SetValue(PressDepthProperty, value); }

    public override void Render(DrawingContext context)
    {
        if (Bounds.Width > 0 && Bounds.Height > 0)
            context.Custom(new DrawHardware(new Rect(Bounds.Size), Part, Amp, Cabinet, Model, Active, Level, PressDepth));
    }

    private sealed class DrawHardware(Rect bounds, HardwarePart part, AmpModel amp, CabinetModel cabinet,
        PedalModel model, bool active, double level, double pressDepth) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => part == HardwarePart.Switch && bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (feature is null) return;
            using var lease = feature.Lease();
            using var paint = new StudioPaint(lease.SkCanvas);
            switch (part)
            {
                case HardwarePart.Amp: AmplifierArt.Head(paint, amp); break;
                case HardwarePart.Cabinet: AmplifierArt.Cabinet(paint, cabinet); break;
                case HardwarePart.Pedalboard: PedalArt.Board(paint); break;
                case HardwarePart.Switch: PedalArt.Footswitch(paint, active, (float)pressDepth); break;
                case HardwarePart.Meter: AmplifierArt.Meter(paint, (float)level); break;
                case HardwarePart.Pedal:
                case HardwarePart.Thumbnail:
                    PedalArt.Enclosure(paint, model, part == HardwarePart.Thumbnail);
                    break;
            }
        }
    }
}
