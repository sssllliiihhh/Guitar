// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using FretRun.App.Controls;
using FretRun.App.Services;
using FretRun.App.ViewModels;
using FretRun.Core;
using FretRun.Engine;

namespace FretRun.App.Views;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        SizeChanged += (_, e) =>
        {
            Classes.Set("narrow", e.NewSize.Width < 1190);
            Classes.Set("short", e.NewSize.Height < 750);
        };
        AddHandler(DragDrop.DropEvent, OnFileDrop);
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        DataContextChanged += OnDataContextChanged;
    }

    public HighwayControl Highway => GuitarHighway;

    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    private void OnConfirmRemoveSong(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { CommandParameter: LibrarySongEntry song } && ViewModel is { } vm)
        {
            RemoveSongButton.Flyout?.Hide();
            vm.RemoveSong(song);
        }
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        vm.SongLoadedForHighway += OnSongLoadedForHighway;
        vm.JudgeEventReceived += OnJudgeEventReceived;
        vm.HighwaySeeked += OnHighwaySeeked;
        vm.SessionStarted += OnSessionStarted;
        vm.SessionStopped += OnSessionStopped;
    }

    private void OnSongLoadedForHighway(Song song, IReadOnlyList<ChartEvent> events)
    {
        GuitarHighway.LoadSong(song, events);
    }

    private void OnJudgeEventReceived(JudgeEvent ev)
    {
        GuitarHighway.NotifyJudgeEvent(ev);
    }

    private void OnHighwaySeeked(double songTimeSec)
    {
        GuitarHighway.ResetGradesFrom(songTimeSec);
    }

    private void OnSessionStarted(GameSession session)
    {
        double videoOffsetSec = (ViewModel?.VideoLatencyOffsetMs ?? 0.0) / 1000.0;
        var vm = ViewModel;
        GuitarHighway.BindLiveProviders(
            () => (vm is { IsGameScrubbing: true } ? vm.PausedSeekSeconds : session.Clock.GetInterpolatedSeconds()) - videoOffsetSec,
            () => session.InputPeakLevel,
            () => session.Clock.IsWaiting);
    }

    private void OnSessionStopped()
    {
        GuitarHighway.StopAnimationLoop();
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        // Do not hijack Space/M when the user is typing inside a TextBox (e.g., search field or SoundFont path).
        var focused = FocusManager?.GetFocusedElement();
        if (focused is TextBox)
        {
            return;
        }

        if (e.Key == Key.Space)
        {
            if ((focused is Button button && button.Classes.Contains("stomp")) ||
                (focused is CheckBox checkBox && checkBox.GetVisualAncestors().OfType<TrackMixerView>().Any()))
                return;

            if (vm.IsCalibrationVisible)
            {
                vm.RecordVideoCalibrationTap();
                e.Handled = true;
            }
            else if (vm.IsSessionActive)
            {
                vm.TogglePause();
                e.Handled = true;
            }
            else if (vm.IsLibraryVisible || vm.IsToneStudioVisible || vm.IsSettingsVisible)
            {
                vm.ToggleSongPreview();
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Escape && vm.IsPlayVisible)
        {
            vm.TogglePause();
            e.Handled = true;
        }
        else if (e.Key == Key.M && vm.IsSessionActive)
        {
            vm.ToggleInputMute();
            e.Handled = true;
        }
    }

    private async void OnImportFileClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm || StorageProvider is null)
        {
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Импорт табулатуры (Guitar Pro / MusicXML / alphaTex)",
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType("Табулатуры")
                {
                    Patterns = ["*.gp", "*.gpx", "*.gp5", "*.gp4", "*.gp3", "*.xml", "*.musicxml", "*.alphatex", "*.tex"]
                }
            ]
        });

        foreach (var file in files)
        {
            if (file.TryGetLocalPath() is { } localPath)
            {
                vm.ImportTabFile(localPath);
            }
        }
    }

    private async void OnImportFolderClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm || StorageProvider is null)
        {
            return;
        }

        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Выберите папку с табулатурами (.gp / .gp5 / .gpx / .xml)",
            AllowMultiple = false
        });

        foreach (var folder in folders)
        {
            if (folder.TryGetLocalPath() is { } localPath)
            {
                vm.ImportTabFolder(localPath);
            }
        }
    }

    private void OnFileDrop(object? sender, DragEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        var items = e.DataTransfer.TryGetFiles();
        if (items is null)
        {
            return;
        }

        foreach (var item in items)
        {
            if (item.TryGetLocalPath() is { } path)
            {
                vm.ImportTabFile(path);
            }
        }
    }
}
