// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace FretRun.App.Controls;

public sealed class SongSeekSlider : Slider
{
    public static readonly DirectProperty<SongSeekSlider, bool> IsScrubbingProperty =
        AvaloniaProperty.RegisterDirect<SongSeekSlider, bool>(nameof(IsScrubbing), slider => slider.IsScrubbing);

    private IPointer? _seekPointer;
    private bool _isScrubbing;

    public SongSeekSlider()
    {
        AddHandler(PointerPressedEvent, BeginScrub, RoutingStrategies.Tunnel);
    }

    protected override Type StyleKeyOverride => typeof(Slider);
    public bool IsScrubbing => _isScrubbing;

    private void BeginScrub(object? sender, PointerPressedEventArgs e)
    {
        if (_seekPointer is not null || !IsEffectivelyEnabled || Track is null ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        e.Handled = true;
        Focus();
        _seekPointer = e.Pointer;
        SetAndRaise(IsScrubbingProperty, ref _isScrubbing, true);
        e.Pointer.Capture(this);
        UpdatePosition(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (e.Pointer != _seekPointer) return;
        UpdatePosition(e);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.Pointer != _seekPointer || e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (IsEffectivelyEnabled) UpdatePosition(e);
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (e.Pointer != _seekPointer) return;
        _seekPointer = null;
        SetAndRaise(IsScrubbingProperty, ref _isScrubbing, false);
    }

    private void UpdatePosition(PointerEventArgs e)
    {
        if (Track is { } track && IsEffectivelyEnabled)
            SetCurrentValue(ValueProperty, Math.Clamp(track.ValueFromPoint(e.GetPosition(track)), Minimum, Maximum));
    }
}
