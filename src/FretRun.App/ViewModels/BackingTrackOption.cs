// SPDX-License-Identifier: GPL-3.0-or-later

using CommunityToolkit.Mvvm.ComponentModel;

namespace FretRun.App.ViewModels;

public sealed partial class BackingTrackOption(int index, string name, Action<int, bool> setMuted) : ObservableObject
{
    public int Index { get; } = index;
    public string Name { get; } = name;

    [ObservableProperty] private bool _isAudible = true;

    partial void OnIsAudibleChanged(bool value) => setMuted(Index, !value);
}
