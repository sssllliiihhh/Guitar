// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using FretRun.App.Controls;
using FretRun.App.Services;
using FretRun.App.ViewModels;
using FretRun.App.Views;
using FretRun.Core;
using FretRun.Import;
using FretRun.TestKit;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(FretRun.App.Tests.TestAppBuilder))]

namespace FretRun.App.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .WithInterFont()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = false
            });
}

public sealed class AppHeadlessTests
{
    [AvaloniaFact]
    public void ToneStudio_RealControlsChangeSoundAndRecallBypassedModels()
    {
        string tempDir = Directory.CreateTempSubdirectory("FretRunStudio_").FullName;
        string chartsDir = Path.Combine(AppContext.BaseDirectory, "charts");
        try
        {
            using var vm = new MainWindowViewModel(tempDir, chartsDir);
            var win = new MainWindow { DataContext = vm, Width = 1060, Height = 660 };
            vm.Navigate("ToneStudio");
            win.Show();
            try
            {
                vm.SelectedFactoryPreset = TonePresetLibrary.CleanSparkle;
                vm.InstallPedal(PedalOption.Find(PedalModel.Fuzz), 1);
                vm.InstallPedal(PedalOption.Find(PedalModel.Phaser), 2);
                win.UpdateLayout();
                using var initialFrame = win.CaptureRenderedFrame();
                Assert.NotNull(initialFrame);
                var studio = win.GetVisualDescendants().OfType<ToneStudioView>().Single();
                var parts = studio.GetVisualDescendants().OfType<StudioHardware>().ToArray();
                Assert.Equal(CabinetModel.Cab1x12Combo, parts.Single(h => h.Part == HardwarePart.Cabinet).Cabinet);
                Assert.Equal(6, parts.Count(h => h.Part == HardwarePart.Switch && h.IsEffectivelyVisible));
                var knobs = studio.GetVisualDescendants().OfType<RotaryKnob>().ToArray();
                Assert.Equal(19, knobs.Length);
                var gain = knobs.Single(k => k.Label == "GAIN");
                var point = gain.TranslatePoint(new Point(41, 33), win)!.Value;
                var initial = vm.AmpGain;
                win.MouseDown(point, MouseButton.Left);
                win.MouseMove(point - new Vector(0, 24));
                win.MouseUp(point - new Vector(0, 24), MouseButton.Left);
                Assert.True(vm.BuildCurrentTonePreset().AmpGain > initial);

                void ClickSwitch(System.Windows.Input.ICommand command)
                {
                    var button = studio.GetVisualDescendants().OfType<Button>()
                        .Single(b => b.Command == command && b.Classes.Contains("stomp"));
                    var center = button.TranslatePoint(new Point(32, 42), win)!.Value;
                    Assert.InRange(center.Y, 0, win.Height);
                    win.MouseDown(center, MouseButton.Left);
                    win.MouseUp(center, MouseButton.Left);
                    win.UpdateLayout();
                }

                ClickSwitch(vm.Pedals[1].ToggleCommand);
                ClickSwitch(vm.Pedals[2].ToggleCommand);
                Assert.False(vm.BuildCurrentTonePreset().GetPedalboard()[1].Enabled);
                Assert.False(vm.BuildCurrentTonePreset().GetPedalboard()[2].Enabled);
                ClickSwitch(vm.Pedals[1].ToggleCommand);
                ClickSwitch(vm.Pedals[2].ToggleCommand);
                Assert.Equal(PedalModel.Fuzz, vm.Pedals[1].Settings.Model);
                Assert.True(vm.Pedals[1].Enabled);
                Assert.Equal(PedalModel.Phaser, vm.Pedals[2].Settings.Model);
                Assert.True(vm.Pedals[2].Enabled);

                var surface = studio.FindControl<Canvas>("Surface")!;
                Point OnBoard(int index) => surface.TranslatePoint(new Point(108 + index * 202, 390), win)!.Value;
                Point InCatalog(PedalModel model)
                {
                    var card = studio.GetVisualDescendants().OfType<Border>()
                        .Single(b => b.Classes.Contains("choice") && b.DataContext is PedalOption item && item.Model == model);
                    return card.TranslatePoint(new Point(16, 20), win)!.Value;
                }
                void Drag(Point from, Point to)
                {
                    win.MouseMove(from);
                    win.MouseDown(from, MouseButton.Left);
                    win.MouseMove(to);
                    win.MouseUp(to, MouseButton.Left);
                    win.UpdateLayout();
                }

                Drag(OnBoard(0), OnBoard(0));
                Assert.True(vm.CatalogOpen);
                Assert.Equal(0, vm.SelectedSlotIndex);
                Drag(InCatalog(PedalModel.Flanger), OnBoard(1));
                Assert.Equal(PedalModel.Flanger, vm.Pedals[1].Option.Model);
                vm.Pedals[1].Dials[0].Value = 2.75f;
                Drag(InCatalog(PedalModel.Flanger), OnBoard(4));
                Assert.Equal(PedalModel.Flanger, vm.Pedals[4].Option.Model);
                Assert.NotEqual(vm.Pedals[1].Settings.First, vm.Pedals[4].Settings.First);
                Drag(OnBoard(1), OnBoard(2));
                Assert.Equal(PedalModel.Phaser, vm.Pedals[1].Option.Model);
                Assert.Equal(2.75f, vm.Pedals[2].Settings.First);
                Drag(OnBoard(2), new Point(20, 25));
                Assert.Equal(2.75f, vm.Pedals[2].Settings.First);
                Drag(InCatalog(PedalModel.Empty), OnBoard(0));
                Assert.False(vm.Pedals[0].Occupied);
                var tremolo = InCatalog(PedalModel.Tremolo);
                Drag(tremolo, tremolo);
                Assert.Equal(PedalModel.Tremolo, vm.Pedals[0].Settings.Model);
                vm.Pedals[0].Toggle();
                vm.SaveToneForSelectedSong();
                var saved = vm.BuildCurrentTonePreset().GetPedalboard();
                var original = vm.SelectedSong;
                vm.SelectedSong = vm.Songs.First(song => song != original);
                vm.SelectedSong = original;
                Assert.Equal(saved.ToArray(), vm.BuildCurrentTonePreset().GetPedalboard().ToArray());
                vm.CatalogOpen = false;
                vm.SelectedFactoryPreset = TonePresetLibrary.BluesCrunch;
                Assert.Equal((double)vm.AmpGain, gain.Value, 4);
                Assert.Equal(AmpModel.BluesTweed, parts.Single(h => h.Part == HardwarePart.Amp).Amp);
                foreach (var preset in TonePresetLibrary.All)
                {
                    vm.SelectedFactoryPreset = preset;
                    win.UpdateLayout();
                    using var frame = win.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    Assert.Equal(preset.Cabinet, parts.Single(h => h.Part == HardwarePart.Cabinet).Cabinet);
                    Assert.Equal(preset.Amp, parts.Single(h => h.Part == HardwarePart.Amp).Amp);
                }
            }
            finally
            {
                win.Close();
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public void CompactWindow_LibraryFiltersSortsAndLoadsSongTuning()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "FretRunAppTest_" + Guid.NewGuid().ToString("N"));
        string chartsDir = Path.Combine(AppContext.BaseDirectory, "charts");
        try
        {
            using var vm = new MainWindowViewModel(tempDir, chartsDir);
            var win = new MainWindow { DataContext = vm };
            win.Width = win.MinWidth;
            win.Height = win.MinHeight;
            win.Show();
            try
            {
                var search = win.GetVisualDescendants().OfType<TextBox>().First(t => t.IsEffectivelyVisible);
                var launch = win.GetVisualDescendants().OfType<Button>().Single(b => b.Command == vm.PlaySelectedWithGuitarCommand);
                Assert.True(launch.IsEffectivelyVisible);
                Assert.True(launch.TranslatePoint(new Point(0, launch.Bounds.Height), win)!.Value.Y <= win.Height);
                search.Text = "No matching title";
                win.UpdateLayout();
                Assert.Empty(vm.Songs);
                Assert.False(vm.CanLaunchSong);
                Assert.False(launch.IsEffectivelyVisible);
                vm.ClearSearchCommand.Execute(null);
                var track = vm.SelectedTrack;
                Assert.NotNull(track);
                vm.LibrarySortIndex = 2;
                Assert.Same(track, vm.SelectedTrack);
                Assert.True(vm.Songs.Count > 1);
                Assert.Equal(vm.Songs.OrderBy(s => s.DurationSec), vm.Songs.AsEnumerable());
                search.Text = "Drop D";
                win.UpdateLayout();
                var song = Assert.Single(vm.Songs);
                Assert.Equal(song, vm.SelectedSong);
                Assert.True(vm.CanLaunchSong);
                Assert.Equal($"0:00 / {song.DurationText}", vm.PreviewTimeText);
                vm.OpenSongTuner();
                Assert.Equal(Tuning.DropD, vm.SelectedTunerPreset);
                Assert.Equal("D2", vm.GuidedStrings[0].TargetNoteName);
                foreach (string screen in new[] { "Tuner", "ToneStudio", "Settings", "Calibration" })
                {
                    vm.Navigate(screen);
                    win.UpdateLayout();
                    using var frame = win.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                }
            }
            finally
            {
                win.Close();
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public void MainWindow_AllScreensRenderWithoutExceptions_AndSaveScreenshots()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "FretRunAppTest_" + Guid.NewGuid().ToString("N"));
        string chartsDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "charts"));
        string screenshotsDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "screenshots"));
        Directory.CreateDirectory(screenshotsDir);

        try
        {
            using var vm = new MainWindowViewModel(tempDir, chartsDir);
            var win = new MainWindow { DataContext = vm, Width = 1280, Height = 780 };
            win.Show();

            // 1. Library screen
            Assert.True(vm.IsLibraryVisible);
            Assert.NotEmpty(vm.Songs);
            SaveWindowScreenshot(win, Path.Combine(screenshotsDir, "library.png"));

            // 2. Tone Studio screen (select Drop D Power Riff -> Modern Metal preset)
            vm.SelectedSong = vm.Songs.FirstOrDefault(s => s.Title.Contains("Drop D", StringComparison.OrdinalIgnoreCase)) ?? vm.Songs[0];
            vm.Navigate("ToneStudio");
            Assert.True(vm.IsToneStudioVisible);
            SaveWindowScreenshot(win, Path.Combine(screenshotsDir, "tone_studio.png"));

            vm.CatalogOpen = true;
            SaveWindowScreenshot(win, Path.Combine(screenshotsDir, "pedal_catalog.png"));
            vm.CatalogOpen = false;

            // 3. Guided Song Tuner screen (Drop D tuning loaded automatically for Drop D Power Riff!)
            vm.Navigate("Tuner");
            Assert.True(vm.IsTunerVisible);
            Assert.Equal(6, vm.GuidedStrings.Count);
            SaveWindowScreenshot(win, Path.Combine(screenshotsDir, "guided_tuner.png"));

            // 4. Calibration screen
            vm.Navigate("Calibration");
            Assert.True(vm.IsCalibrationVisible);
            SaveWindowScreenshot(win, Path.Combine(screenshotsDir, "calibration.png"));

            // 5. Settings screen
            vm.AudioDevices.Clear();
            vm.AudioDevices.Add(new AudioDeviceInfo("test", "USB Audio Interface", AudioBackendType.WasapiShared, 2, 2, 48000, true));
            vm.SelectedAudioDevice = vm.AudioDevices[0];
            vm.Navigate("Settings");
            Assert.True(vm.IsSettingsVisible);
            SaveWindowScreenshot(win, Path.Combine(screenshotsDir, "settings.png"));

            // 6. Gameplay Highway screen with chord chart + live feedback
            var song = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.BasicChordsProgression, generateBackingMidi: false);
            vm.PlayingTitle = song.Title;
            vm.PlayingArtist = $"{song.Artist} • {song.Tuning.Name}";
            vm.LiveScore = 4850;
            vm.LiveCombo = 14;
            vm.LiveMultiplier = 2;
            vm.LiveAccuracy = 96.5;
            vm.ActiveScreen = "Play";
            win.Highway.LoadSong(song, song.Events);
            win.Highway.CurrentTimeSec = 1.15;
            win.Highway.NotifyJudgeEvent(new JudgeEvent(0, HitGrade.Perfect, 4.2, 40, 200, 14, 2));
            SaveWindowScreenshot(win, Path.Combine(screenshotsDir, "gameplay_highway.png"));

            // 7. Results screen with heatmap
            var sampleResult = new SessionResult(
                TotalScore: 6420,
                MaxCombo: 18,
                AccuracyPercent: 93.8,
                Stars: 4,
                PerfectCount: 12,
                GoodCount: 3,
                OkCount: 0,
                MissCount: 1,
                WrongNoteCount: 0,
                ExtraOnsets: 1,
                Measures:
                [
                    new MeasureStats(0, 4, 4, 4, 0, 0, 0, 0),
                    new MeasureStats(1, 4, 4, 3, 1, 0, 0, 0),
                    new MeasureStats(2, 4, 3, 2, 1, 0, 1, 0),
                    new MeasureStats(3, 4, 4, 3, 1, 0, 0, 0)
                ],
                Sections:
                [
                    new SectionStats("Verse", 0, 6.0, 8, 8, 100.0),
                    new SectionStats("Bridge", 6.0, 12.0, 8, 7, 87.5)
                ],
                WeakestSection: new SectionStats("Bridge", 6.0, 12.0, 8, 7, 87.5));

            vm.PopulateResultsScreen(sampleResult);
            vm.ActiveScreen = "Results";
            Assert.True(vm.IsResultsVisible);
            Assert.Equal("★★★★☆", vm.StarsDisplay);
            SaveWindowScreenshot(win, Path.Combine(screenshotsDir, "results.png"));

            win.Close();
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BrowserHelper_BuildsCleanOfficialTabSiteUrlsOnly()
    {
        Assert.Equal("https://www.songsterr.com/?pattern=Nirvana", BrowserHelper.BuildSongsterrSearchUrl("Nirvana"));
        Assert.Equal("https://www.ultimate-guitar.com/search.php?search_type=title&value=Nirvana", BrowserHelper.BuildUltimateGuitarSearchUrl("Nirvana"));
        Assert.Equal("https://musescore.com/sheetmusic?text=Nirvana", BrowserHelper.BuildMuseScoreSearchUrl("Nirvana"));
        Assert.Equal("https://www.guitar-pro.com/c/10-mysongbook", BrowserHelper.BuildMySongBookUrl());
    }

    [Fact]
    public void LibraryRepository_PersistsSongsAndHighScores()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"fretrun_test_{Guid.NewGuid():N}.db");
        try
        {
            var repo = new LibraryRepository(dbPath);
            var song = TabImporter.LoadFromAlphaTex(AlphaTexFixtures.OdeToJoy, generateBackingMidi: false);
            string id = repo.UpsertSong(song, @"C:\virtual\ode_to_joy.alphatex");

            var dummyResult = new SessionResult(5200, 22, 97.5, 5, 20, 2, 0, 0, 0, 0, [], [], null);
            repo.RecordResult(id, dummyResult, "Guitar");

            var songs = repo.GetAllSongs("Ode");
            Assert.Single(songs);
            Assert.Equal(5200, songs[0].BestScore);
            Assert.Equal(5, songs[0].BestStars);

            var top = repo.GetTopScores(id);
            Assert.Single(top);
            Assert.Equal("Guitar", top[0].Mode);

            // Verify per-song custom tone preset persistence in SQLite
            var customMetal = TonePresetLibrary.ModernMetal with { AmpGain = 0.91f, DelayEnabled = true };
            repo.SavePresetForSong(id, customMetal, saveCustomParameters: true);
            var loadedPreset = repo.GetPresetForSong(id, TonePresetLibrary.CleanSparkle.Id);
            Assert.Equal(TonePresetLibrary.ModernMetal.Id, loadedPreset.Id);
            Assert.Equal(0.91f, loadedPreset.AmpGain, 3);
            Assert.True(loadedPreset.DelayEnabled);
        }
        finally
        {
            try { File.Delete(dbPath); } catch { }
        }
    }

    private static void SaveWindowScreenshot(MainWindow win, string path)
    {
        win.UpdateLayout();
        using var frame = win.CaptureRenderedFrame();
        Assert.NotNull(frame);
#pragma warning disable CS0618
        frame.Save(path);
#pragma warning restore CS0618
    }
}
