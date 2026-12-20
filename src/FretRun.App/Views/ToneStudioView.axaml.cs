// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using FretRun.App.Controls;
using FretRun.App.ViewModels;
using Avalonia.Data.Converters;
using FretRun.Core;

namespace FretRun.App.Views;

public sealed partial class ToneStudioView : UserControl
{
    public ToneStudioView() => InitializeComponent();

    private IPointer? _pointer;
    private Point _start;
    private object? _source;

    private void StartPedalGesture(object? sender, PointerPressedEventArgs e)
    {
        if (_pointer is not null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            sender is not Control { DataContext: PedalSlot or PedalOption } control) return;
        if (e.Source is Visual source && source.GetSelfAndVisualAncestors()
                .TakeWhile(visual => visual != control).Any(visual => visual is Button or RotaryKnob)) return;

        _start = e.GetPosition(Surface);
        _source = control.DataContext;
        _pointer = e.Pointer;
        control.Focus();
        _pointer.Capture(this);
        e.Handled = true;
    }

    private void ChooseByKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not Control control || e.Source != control) return;
        Select(control.DataContext);
        e.Handled = true;
    }

    private void Select(object? item)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        if (item is PedalOption option)
            vm.InstallPedal(option, vm.SelectedSlotIndex);
        else if (item is PedalSlot slot)
        {
            int index = vm.Pedals.IndexOf(slot);
            if (index < 0) return;
            vm.SelectedSlotIndex = index;
            vm.CatalogOpen = true;
        }
    }

    private int Target(PointerEventArgs e)
    {
        var pt = e.GetPosition(Slots);
        return new Rect(Slots.Bounds.Size).Contains(pt) ? Math.Min(4, (int)(pt.X / 202)) : -1;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (e.Pointer != _pointer) return;
        Point pt = e.GetPosition(Surface);
        if (!DragPreview.IsVisible)
        {
            if (((Vector)(pt - _start)).Length < 5) return;
            if (_source is PedalOption)
            {
                CatalogShade.IsVisible = CatalogDropTargets.IsVisible = true;
                SelectionMark.Opacity = 0;
            }
        }
        Ghost.Model = _source is PedalSlot slot ? slot.Option.Model : ((PedalOption)_source!).Model;
        DragPreview.IsVisible = true;
        Canvas.SetLeft(DragPreview, Math.Clamp(pt.X - 45, 0, 934));
        Canvas.SetTop(DragPreview, Math.Clamp(pt.Y - 65, 0, 406));
        int target = Target(e);
        DropMark.IsVisible = target >= 0;
        Canvas.SetLeft(DropMark, 16 + 202 * target);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.Pointer != _pointer) return;
        int target = Target(e);
        var source = _source;
        bool drag = DragPreview.IsVisible || ((Vector)(e.GetPosition(Surface) - _start)).Length >= 5;
        _pointer.Capture(null);
        e.Handled = true;
        if (!drag) Select(source);
        else if (target >= 0 && DataContext is MainWindowViewModel vm)
        {
            if (source is PedalSlot slot) vm.SwapPedals(vm.Pedals.IndexOf(slot), target);
            if (source is PedalOption option) vm.InstallPedal(option, target);
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (e.Pointer != _pointer) return;
        _pointer = null;
        _source = null;
        DragPreview.IsVisible = DropMark.IsVisible = false;
        CatalogShade.IsVisible = CatalogDropTargets.IsVisible = false;
        SelectionMark.Opacity = 1;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && _pointer != null)
        {
            _pointer.Capture(null);
            e.Handled = true;
        }
    }

    public static readonly FuncValueConverter<object, string> ModelLabel = new(value => value switch
    {
        AmpModel.CleanTwin => "American Twin",
        AmpModel.AcousticPreamp => "Acoustic Preamp",
        AmpModel.BluesTweed => "Blues Tweed",
        AmpModel.BritishCrunch => "British Crunch",
        AmpModel.ModernHighGain => "Modern High Gain",
        CabinetModel.Cab1x12Combo => "1×12 Combo",
        CabinetModel.Cab2x12Open => "2×12 Open",
        CabinetModel.Cab4x12Vintage30 => "4×12 Vintage 30",
        CabinetModel.Cab4x12Modern => "4×12 Modern",
        CabinetModel.DirectAcoustic => "Acoustic DI",
        CabinetModel.Bypass => "Без кабинета",
        _ => value?.ToString() ?? ""
    });

    public static readonly FuncValueConverter<bool, double> SwitchDepth = new(pressed => pressed ? 1d : 0d);
}
