// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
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
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = false
            });
}

public sealed class AppHeadlessTests
{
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

            // 3. Guided Song Tuner screen (Drop D tuning loaded automatically for Drop D Power Riff!)
            vm.Navigate("Tuner");
            Assert.True(vm.IsTunerVisible);
            Assert.Equal(6, vm.GuidedStrings.Count);
            SaveWindowScreenshot(win, Path.Combine(screenshotsDir, "guided_tuner.png"));

            // 4. Calibration screen
            vm.Navigate("Calibration");
            Assert.True(vm.IsCalibrationVisible);

            // 5. Settings screen
            vm.Navigate("Settings");
            Assert.True(vm.IsSettingsVisible);

            // 5. Gameplay Highway screen with chord chart + live feedback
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

            // 6. Results screen with heatmap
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
        var frame = win.CaptureRenderedFrame();
        if (frame is not null)
        {
#pragma warning disable CS0618
            frame.Save(path);
#pragma warning restore CS0618
        }
    }
}
