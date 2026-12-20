// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Animation;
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
using SkiaSharp;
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
    public void Library_RemoveButtonDeletesTheEntryAndKeepsTheTabFile()
    {
        string tempDir = Directory.CreateTempSubdirectory("FretRunRemoveSong_").FullName;
        try
        {
            string charts = Directory.CreateDirectory(Path.Combine(tempDir, "charts")).FullName;
            string path = Path.Combine(charts, "lesson.alphatex");
            File.WriteAllText(path, AlphaTexFixtures.OpenStringsWarmup);
            string dbPath = Path.Combine(tempDir, "fretrun.db");
            using var vm = new MainWindowViewModel(tempDir, charts);
            var selected = Assert.Single(vm.Songs);
            var repository = new LibraryRepository(dbPath);
            repository.RecordResult(selected.Id, new SessionResult(10000, 4, 100, 5, 4, 0, 0, 0, 0, 0, [], [], null), "Guitar");
            repository.SavePresetForSong(selected.Id, TonePresetLibrary.ModernMetal, saveCustomParameters: false);

            var win = new MainWindow { DataContext = vm };
            win.Show();
            try
            {
                var button = win.FindControl<Button>("RemoveSongButton")!;
                var confirmation = Assert.IsType<Flyout>(button.Flyout);
                confirmation.ShowAt(button);
                Assert.Single(vm.Songs);
                var content = Assert.IsType<StackPanel>(confirmation.Content);
                var confirm = Assert.Single(content.Children.OfType<Button>());
                confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

                Assert.Empty(vm.Songs);
                Assert.Null(vm.SelectedSong);
                Assert.True(File.Exists(path));
                Assert.Empty(repository.GetTopScores(selected.Id));
                Assert.Equal(TonePresetLibrary.CleanSparkle.Id,
                    repository.GetPresetForSong(selected.Id, TonePresetLibrary.CleanSparkle.Id).Id);
                repository.SeedBuiltinCharts(charts);
                Assert.Empty(repository.GetAllSongs());

                vm.ImportTabFile(path);
                var restored = Assert.Single(vm.Songs);
                Assert.False(restored.HasRecord);
            }
            finally
            {
                win.Close();
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [AvaloniaFact]
    public void HighwayRows_ShowFutureNotesBelowAndAdvanceTheCurrentRow()
    {
        string tempDir = Directory.CreateTempSubdirectory("FretRunHighwayRows_").FullName;
        try
        {
            using var vm = new MainWindowViewModel(tempDir, Path.Combine(tempDir, "charts"));
            var win = new MainWindow { DataContext = vm, Width = 1060, Height = 660 };
            vm.ActiveScreen = "Play";
            win.Show();
            try
            {
                var picker = win.FindControl<ComboBox>("HighwayRowPicker")!;
                picker.SelectedItem = 3;
                win.UpdateLayout();
                Assert.Equal(3, win.Highway.RowCount);
                Assert.InRange(picker.TranslatePoint(new Point(picker.Bounds.Width, 0), win)!.Value.X, 0, win.Width);

                var notes = new[] { 0.5, 3.5, 6.5 }.Select((time, index) =>
                    new ChartEvent(index, time, 0.1, [new ChartNote(time, 0.1, index, 3, 43 + index, [])], null, index, 0)).ToArray();
                win.Highway.LoadSong(new Song
                {
                    Title = "Wrapped chart",
                    Tuning = Tuning.EStandard,
                    Events = notes,
                    TempoMap = [new TempoPoint(0, 120, 4, 4)],
                    Sections = [],
                    DurationSec = 9
                });

                int RowForNote(SKBitmap image, SKColor color)
                {
                    var origin = win.Highway.TranslatePoint(new Point(), win)!.Value;
                    int x0 = (int)origin.X;
                    int y0 = (int)origin.Y + 30;
                    int width = (int)win.Highway.Bounds.Width;
                    int height = (int)win.Highway.Bounds.Height - 30;
                    for (int y = 0; y < height; y++)
                        for (int x = 100; x < width; x++)
                            if (image.GetPixel(x0 + x, y0 + y) == color) return Math.Min(2, 3 * y / height);
                    return -1;
                }

                SKBitmap Capture()
                {
                    using var frame = win.CaptureRenderedFrame()!;
                    using var stream = new MemoryStream();
                    frame.Save(stream, PngBitmapEncoderOptions.Default);
                    return SKBitmap.Decode(stream.ToArray());
                }

                var red = new SKColor(0xEF, 0x44, 0x44);
                var amber = new SKColor(0xF5, 0x9E, 0x0B);
                var blue = new SKColor(0x3B, 0x82, 0xF6);
                using (var atStart = Capture())
                {
                    Assert.Equal(0, RowForNote(atStart, red));
                    Assert.Equal(1, RowForNote(atStart, amber));
                    Assert.Equal(2, RowForNote(atStart, blue));
                }

                win.Highway.CurrentTimeSec = 3.0;
                using var next = Capture();
                Assert.Equal(-1, RowForNote(next, red));
                Assert.Equal(0, RowForNote(next, amber));
                Assert.Equal(1, RowForNote(next, blue));
            }
            finally
            {
                win.Close();
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [AvaloniaFact]
    public void PausedGame_SeeksOnDragReleaseAndStaysPaused()
    {
        string tempDir = Directory.CreateTempSubdirectory("FretRunPausedSeek_").FullName;
        try
        {
            using var vm = new MainWindowViewModel(tempDir, Path.Combine(AppContext.BaseDirectory, "charts"))
            {
                BackingEnabled = false,
                MetronomeEnabled = false,
                GuitarMonitoringEnabled = false
            };
            var win = new MainWindow { DataContext = vm };
            win.Show();
            try
            {
                vm.PlaySelectedDemo();
                var session = Assert.IsType<FretRun.Engine.GameSession>(vm.ActiveSession);
                var slider = win.FindControl<SongSeekSlider>("GameSeekSlider")!;
                Assert.False(slider.IsEffectivelyVisible);

                vm.TogglePause();
                win.UpdateLayout();
                Assert.True(slider.IsEffectivelyVisible);
                Assert.True(session.Clock.IsPaused);
                double before = session.Clock.Seconds;
                Point At(double fraction) =>
                    slider.TranslatePoint(new Point(slider.Bounds.Width * fraction, slider.Bounds.Height / 2), win)!.Value;

                win.MouseDown(At(0.25), MouseButton.Left);
                Assert.True(vm.IsGameScrubbing);
                win.MouseMove(At(0.65));
                Assert.InRange(vm.PausedSeekSeconds / session.Song.DurationSec, 0.60, 0.70);
                Assert.Equal(before, session.Clock.Seconds);
                win.MouseUp(At(0.75), MouseButton.Left);

                Assert.False(vm.IsGameScrubbing);
                Assert.True(session.Clock.IsPaused);
                Assert.InRange(session.Clock.Seconds / session.Song.DurationSec, 0.70, 0.80);
                Assert.Equal(vm.PausedSeekSeconds, session.Clock.Seconds, 3);

                vm.TogglePause();
                Assert.False(session.Clock.IsPaused);
                Assert.False(slider.IsEffectivelyVisible);

                string songId = vm.SelectedSong!.Id;
                vm.FinishSessionNow();
                Assert.True(vm.ResultIsDemo);
                Assert.Equal(100.0, vm.LastResult!.AccuracyPercent);
                var repo = new LibraryRepository(Path.Combine(tempDir, "fretrun.db"));
                Assert.Empty(repo.GetTopScores(songId));
            }
            finally
            {
                win.Close();
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [AvaloniaFact]
    public void SongSeekSlider_JumpsOnPressAndFollowsThePointerOutsideTheTrack()
    {
        var slider = new SongSeekSlider { Minimum = 0, Maximum = 100, Width = 400, Height = 40 };
        var win = new Window { Width = 480, Height = 130, Content = slider };
        win.Show();
        try
        {
            win.UpdateLayout();
            Point At(double x) => slider.TranslatePoint(new Point(x, 20), win)!.Value;

            win.MouseDown(At(100), MouseButton.Left);
            Assert.True(slider.IsScrubbing);
            Assert.InRange(slider.Value, 20, 30);
            win.MouseMove(At(300));
            Assert.InRange(slider.Value, 70, 80);
            win.MouseMove(At(420));
            Assert.Equal(100, slider.Value);
            win.MouseUp(At(200), MouseButton.Left);
            Assert.False(slider.IsScrubbing);
            Assert.InRange(slider.Value, 48, 52);
        }
        finally
        {
            win.Close();
        }
    }

    [AvaloniaFact]
    public void TrackMixer_UsesSelectedSongAndKeepsMuteWhenChangingMainTrack()
    {
        string tempDir = Directory.CreateTempSubdirectory("FretRunMixer_").FullName;
        try
        {
            string path = Path.Combine(tempDir, "duet.alphatex");
            File.WriteAllText(path, """
                \title "Duet"
                .
                \track "Lead"
                :4 0.6 0.5 0.4 0.3
                \track "Rhythm"
                :4 0.2 0.1 0.2 0.1
                """);
            using var vm = new MainWindowViewModel(tempDir, Path.Combine(tempDir, "charts"));
            vm.ImportTabFile(path);
            vm.Navigate("ToneStudio");
            var win = new MainWindow { DataContext = vm };
            win.Show();
            try
            {
                var button = win.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.IsEffectivelyVisible && b.Flyout is Flyout { Content: TrackMixerView });
                var flyout = Assert.IsType<Flyout>(button.Flyout);
                flyout.ShowAt(button);
                var mixer = Assert.IsType<TrackMixerView>(flyout.Content);
                Assert.Same(vm, mixer.DataContext);
                var backingVolume = Assert.Single(mixer.GetVisualDescendants().OfType<Slider>());
                backingVolume.SetCurrentValue(Slider.ValueProperty, 0.8);
                Assert.Equal(0.8f, vm.BackingVolume, 3);
                var entry = Assert.Single(vm.BackingTracks);
                Assert.Equal("Rhythm", entry.Name);
                var checkBox = mixer.GetVisualDescendants().OfType<CheckBox>().Single(b => b.DataContext == entry);
                checkBox.IsChecked = false;
                Assert.False(entry.IsAudible);
                flyout.Hide();

                vm.SelectedTrack = vm.SelectedSongTracks[1];
                Assert.Equal("Lead", Assert.Single(vm.BackingTracks).Name);
                vm.SelectedTrack = vm.SelectedSongTracks[0];
                Assert.False(Assert.Single(vm.BackingTracks).IsAudible);
            }
            finally
            {
                win.Close();
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task AudioMatch_AppliesAlternativesAndRestoresCustomTone()
    {
        string dataDir = Directory.CreateTempSubdirectory("FretRunAudioMatch_").FullName;
        try
        {
            var (samples, rate) = Audio.WavFileHelper.ReadMonoFloatWav(
                Path.Combine(AppContext.BaseDirectory, "../../../../../docs/electric-guitar.wav"));
            using var vm = new MainWindowViewModel(dataDir, captureOutput: _ => Task.FromResult((samples[..(rate * 5)], rate)));
            var win = new MainWindow { DataContext = vm, Width = 1060, Height = 660 };
            vm.Navigate("ToneStudio");
            win.Show();
            try
            {
                vm.SelectedFactoryPreset = TonePresetLibrary.ModernMetal;
                vm.AmpGain = .35f;
                vm.InstallPedal(PedalOption.Find(PedalModel.Fuzz), 1);
                var original = vm.BuildCurrentTonePreset();
                await vm.MatchSystemAudioCommand.ExecuteAsync(null);
                win.UpdateLayout();
                Assert.Equal(4, vm.AudioMatches.Length);
                var tuned = vm.AudioMatches[0].Tone;
                Assert.True(vm.AudioMatches[0].IsSelected);
                Assert.Equal(tuned.AmpGain, vm.AmpGain);
                Assert.Equal(tuned.GetPedalboard().ToArray(), vm.BuildCurrentTonePreset().GetPedalboard().ToArray());
                vm.SaveToneForSelectedSong();
                var library = new LibraryRepository(Path.Combine(dataDir, "fretrun.db"));
                var saved = library.GetPresetForSong(vm.SelectedSong!.Id, "");
                Assert.Equal(tuned.AmpGain, saved.AmpGain);
                Assert.Equal(tuned.Cabinet, saved.Cabinet);
                Assert.Equal(tuned.GetPedalboard().ToArray(), saved.GetPedalboard().ToArray());
                var alternatives = win.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.IsEffectivelyVisible && b.Command == vm.ChooseAudioMatchCommand).ToArray();
                Assert.Equal(4, alternatives.Length);
                alternatives[1].Command!.Execute(alternatives[1].CommandParameter);
                Assert.Same(vm.AudioMatches[1].Tone, vm.SelectedFactoryPreset);
                Assert.Equal(vm.AudioMatches[1].Tone.GetPedalboard().ToArray(), vm.BuildCurrentTonePreset().GetPedalboard().ToArray());
                vm.AmpGain = .45f;
                Assert.DoesNotContain(vm.AudioMatches, m => m.IsSelected);
                vm.UndoAudioMatchCommand.Execute(null);
                Assert.Empty(vm.AudioMatches);
                Assert.Equal(original.AmpGain, vm.AmpGain);
                Assert.Equal(original.GetPedalboard().ToArray(), vm.BuildCurrentTonePreset().GetPedalboard().ToArray());
            }
            finally { win.Close(); }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dataDir, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task AudioMatch_DoesNotReplaceToneAfterManualEditOrNavigation()
    {
        string dataDir = Directory.CreateTempSubdirectory("FretRunAudioCancel_").FullName;
        try
        {
            using var vm = new MainWindowViewModel(dataDir, captureOutput: async token =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return (Array.Empty<float>(), 48000);
            });
            vm.Navigate("ToneStudio");
            var first = vm.MatchSystemAudioCommand.ExecuteAsync(null);
            vm.AmpGain = .33f;
            await first.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(.33f, vm.AmpGain);
            var second = vm.MatchSystemAudioCommand.ExecuteAsync(null);
            vm.Navigate("Library");
            await second.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Empty(vm.AudioMatches);
            Assert.Empty(vm.AudioMatchMessage);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dataDir, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task AudioMatch_MutesOnlyLiveOutputAndRestoresItOnCompletionErrorAndCancellation()
    {
        string dataDir = Directory.CreateTempSubdirectory("FretRunAudioMute_").FullName;
        try
        {
            using var audio = new LiveInputBackend();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var vm = new MainWindowViewModel(dataDir, createLiveMonitorBackend: _ => audio, captureOutput: async token =>
            {
                started.SetResult();
                await release.Task.WaitAsync(token);
                return (new float[48000], 48000);
            });
            vm.Navigate("FreePlay");
            vm.SelectedFactoryPreset = TonePresetLibrary.AmbientClean;
            Assert.Contains(audio.Render(), x => Math.Abs(x) > .001f);
            foreach (string outcome in new[] { "complete", "error", "cancel", "disable" })
            {
                started = new(TaskCreationOptions.RunContinuationsAsynchronously);
                release = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var pending = vm.MatchSystemAudioCommand.ExecuteAsync(null);
                await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.True(vm.GuitarMonitoringEnabled);
                Assert.True(audio.IsRunning);
                Assert.All(audio.Render(), x => Assert.Equal(0f, x));
                vm.GuitarMonitoringEnabled = false;
                if (outcome != "disable") vm.GuitarMonitoringEnabled = true;
                Assert.All(audio.Render(), x => Assert.Equal(0f, x));

                if (outcome == "cancel") vm.MatchSystemAudioCommand.Cancel();
                else if (outcome == "error") release.SetException(new IOException("Test device disconnected"));
                else release.SetResult();
                await pending.WaitAsync(TimeSpan.FromSeconds(3));
                if (outcome == "disable") Assert.All(audio.Render(), x => Assert.Equal(0f, x));
                else Assert.Contains(audio.Render(), x => Math.Abs(x) > .001f);
                Assert.Equal(1, audio.StartCount);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dataDir, recursive: true);
        }
    }

    [AvaloniaFact]
    public void FreePlay_RoutesLiveInputAndKeepsItsRigSeparateFromTheSong()
    {
        string dataDir = Directory.CreateTempSubdirectory("FretRunFreePlay_").FullName;
        string chartsDir = Path.Combine(AppContext.BaseDirectory, "charts");
        try
        {
            using var audio = new LiveInputBackend();
            using var vm = new MainWindowViewModel(dataDir, chartsDir, _ => audio);
            var songTone = vm.BuildCurrentTonePreset();
            var win = new MainWindow { DataContext = vm, Width = 1060, Height = 660 };
            win.Show();
            try
            {
                vm.Navigate("FreePlay");
                Assert.True(vm.IsFreePlayVisible);
                var studio = win.GetVisualDescendants().OfType<ToneStudioView>().Single();
                Assert.True(studio.IsEffectivelyVisible);
                Assert.False(studio.FindControl<StackPanel>("SongStudioActions")!.IsEffectivelyVisible);
                Assert.True(vm.IsLiveJamRunning);
                Assert.True(audio.IsRunning);
                vm.Navigate("FreePlay");
                Assert.Equal(1, audio.StartCount);
                Assert.False(vm.IsTunerRunning);
                Assert.False(vm.IsSessionActive);

                var clean = audio.Render();
                Assert.Contains(clean, sample => Math.Abs(sample) > 0.001f);
                vm.SelectedFactoryPreset = TonePresetLibrary.BluesCrunch;
                vm.InstallPedal(PedalOption.Find(PedalModel.Fuzz), 1);
                var fuzz = audio.Render();
                Assert.False(clean.SequenceEqual(fuzz));
                vm.Pedals[1].Toggle();
                Assert.False(vm.Pedals[1].Enabled);
                Assert.False(fuzz.SequenceEqual(audio.Render()));

                vm.Navigate("ToneStudio");
                Assert.False(audio.IsRunning);
                Assert.Equal(songTone.Id, vm.BuildCurrentTonePreset().Id);
                Assert.Equal(songTone.GetPedalboard().ToArray(), vm.BuildCurrentTonePreset().GetPedalboard().ToArray());
                using var reloadedAudio = new LiveInputBackend();
                using var reloaded = new MainWindowViewModel(dataDir, chartsDir, _ => reloadedAudio);
                reloaded.Navigate("FreePlay");
                Assert.Equal(TonePresetLibrary.BluesCrunch, reloaded.SelectedFactoryPreset);
                Assert.Equal(PedalModel.Fuzz, reloaded.Pedals[1].Settings.Model);
                Assert.False(reloaded.Pedals[1].Enabled);
            }
            finally
            {
                win.Close();
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dataDir, recursive: true);
        }
    }

    [Fact]
    public void ExerciseCards_AcceptTheirOwnNotesAndRejectWrongThirds()
    {
        static List<Dsp.ExerciseAttempt> Play(ExerciseCard target, float[] audio, int rate = 48000)
        {
            var detector = new Dsp.ExerciseDetector(rate);
            var results = new List<Dsp.ExerciseAttempt>();
            for (int i = 0; i + detector.HopSize <= audio.Length; i += detector.HopSize)
                if (detector.ProcessHop(audio.AsSpan(i, detector.HopSize), target.Midi) is { } result)
                    results.Add(result);
            return results;
        }
        var cards = ExerciseSet.All.SelectMany(s => s.Cards).Distinct().ToArray();
        foreach (var card in cards)
        {
            var example = card.Example();
            Assert.Equal(card.Midi, example.Events[^1].Notes.Select(n => n.Midi));
            Assert.Equal(card.Midi.Length == 1 ? 1 : card.Midi.Length + 1, example.Events.Count);
            var attempts = Play(card, SyntheticGuitar.RenderChord(card.Midi, .55));
            Assert.True(attempts.Count == 1 && attempts[0].Correct, $"{card.Name}: {string.Join(", ", attempts)}");
            var sampled = Synth.DemoGuitarSynth.RenderDemoPerformance(example, eventsOverride:
                [example.Events[^1] with { TimeSec = .2 }]);
            Assert.Contains(Play(card, sampled), attempt => attempt.Correct);
        }
        foreach (var minor in new[] { "Em", "Am", "Dm" })
        {
            var target = cards.Single(c => c.Name == minor);
            var major = cards.Single(c => c.Name == minor[..1]);
            Assert.False(Assert.Single(Play(target, SyntheticGuitar.RenderChord(major.Midi, .55))).Correct);
        }
        var openE = SyntheticGuitar.RenderChord([40], .55);
        foreach (var chord in cards.Where(c => c.Midi.Length > 1))
        {
            var attempts = Play(chord, openE);
            Assert.False(Assert.Single(attempts).Correct, $"{chord.Name}: {string.Join(", ", attempts)}");
        }
        foreach (var chord in ExerciseSet.All.Single(s => s.IsSprint).Cards)
        {
            var audio = SyntheticGuitar.RenderChord(chord.Midi, .45, new GuitarRenderOptions(SampleRate: 44100));
            Assert.True(Assert.Single(Play(chord, audio, 44100)).Correct, chord.Name);
        }
    }

    [AvaloniaFact]
    public async Task Exercises_RetryAdvancePauseFinishAndReleaseAudio()
    {
        string dataDir = Directory.CreateTempSubdirectory("FretRunExercises_").FullName;
        try
        {
            using var audio = new LiveInputBackend();
            using var vm = new MainWindowViewModel(dataDir, createLiveMonitorBackend: _ => audio);
            var win = new MainWindow { DataContext = vm, Width = 1060, Height = 660 };
            win.Show();
            try
            {
                vm.Navigate("Exercises");
                win.UpdateLayout();
                var board = win.GetVisualDescendants().OfType<ChordDiagram>().Single(b => b.IsEffectivelyVisible);
                Assert.True(board.IsEffectivelyVisible);
                Assert.Equal("Em", board.Card?.Name);
                using var frame = win.CaptureRenderedFrame();
                Assert.NotNull(frame);
                vm.ToggleExerciseCommand.Execute(null);
                Assert.True(audio.IsRunning);
                audio.Strum([40, 47, 52, 56, 59, 64]);
                for (int i = 0; i < 100 && !vm.ExerciseMistake; i++) await Task.Delay(20);
                Assert.True(vm.ExerciseMistake);
                Assert.Equal("Em", vm.ExerciseCard.Name);
                audio.Strum(vm.ExerciseCard.Midi);
                for (int i = 0; i < 100 && vm.ExerciseProgress == 0; i++) await Task.Delay(20);
                Assert.Equal("Am", vm.ExerciseCard.Name);
                vm.ToggleExerciseCommand.Execute(null);
                Assert.False(audio.IsRunning);
                vm.ToggleExerciseCommand.Execute(null);
                Assert.Equal("Am", vm.ExerciseCard.Name);
                vm.ShuffleExerciseCommand.Execute(null);
                Assert.False(audio.IsRunning);
                Assert.Equal(0, vm.ExerciseProgress);
                var shown = new HashSet<string>();
                for (int i = 0; i < 8; i++)
                {
                    Assert.True(shown.Add(vm.ExerciseCard.Name));
                    vm.SkipExerciseCardCommand.Execute(null);
                }
                Assert.True(vm.ExerciseComplete);
                Assert.Equal("Em", ExerciseSet.All[0].Cards[0].Name);
                vm.SelectedExercise = vm.Exercises.Single(s => s.Title == "Открытые струны");
                Assert.False(audio.IsRunning);
                vm.ToggleExerciseCommand.Execute(null);
                for (int i = 1; i < vm.SelectedExercise.Cards.Length; i++) vm.SkipExerciseCardCommand.Execute(null);
                audio.Strum(vm.ExerciseCard.Midi);
                for (int i = 0; i < 100 && !vm.ExerciseComplete; i++) await Task.Delay(20);
                Assert.True(vm.ExerciseComplete);
                Assert.False(audio.IsRunning);
                Assert.Equal(100, vm.ExerciseProgress);
                vm.ToggleExerciseCommand.Execute(null);
                Assert.True(audio.IsRunning);
                Assert.Equal(0, vm.ExerciseProgress);
                vm.Navigate("ToneStudio");
                Assert.False(audio.IsRunning);
            }
            finally { win.Close(); }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dataDir, recursive: true);
        }
    }

    private sealed class PracticeClock : TimeProvider
    {
        public int Seconds { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Seconds * 1000L;
    }

    [AvaloniaFact]
    public async Task ChordSprint_HidesHintsCyclesTargetsAndRecordsOnlyFinishedMinutes()
    {
        string dataDir = Directory.CreateTempSubdirectory("FretRunSprint_").FullName;
        try
        {
            var clock = new PracticeClock();
            using var audio = new LiveInputBackend();
            using var vm = new MainWindowViewModel(dataDir, createLiveMonitorBackend: _ => audio, timeProvider: clock);
            var win = new MainWindow { DataContext = vm, Width = 1060, Height = 660 };
            win.Show();
            try
            {
                vm.Navigate("Exercises");
                vm.SelectedExercise = vm.Exercises.Single(s => s.IsSprint);
                Assert.True(vm.PlayChordCues);
                vm.GuitarMonitoringEnabled = false;
                win.UpdateLayout();
                Assert.Equal("?", vm.SprintPrompt);
                Assert.False(vm.CanSkipExercise);
                Assert.DoesNotContain(win.GetVisualDescendants().OfType<ChordDiagram>(), b => b.IsEffectivelyVisible);
                vm.ToggleExerciseCommand.Execute(null);
                Assert.Equal("1:00", vm.ExerciseStep);
                Assert.Equal(vm.ExerciseCard.Name, vm.SprintPrompt);
                var names = new HashSet<string>();
                for (int i = 0; i < 8; i++)
                {
                    var previous = vm.SprintPrompt;
                    Assert.True(names.Add(previous));
                    // No guitar input. Verify that the cue itself sounds like the requested
                    // chord and a skip can interrupt it without layering the two chords.
                    var cue = audio.RenderSilence(12000);
                    var mono = Enumerable.Range(0, cue.Length / 2).Select(frame => cue[frame * 2]).ToArray();
                    var chord = new Dsp.ChordVerifier().Verify(mono.AsSpan(5400, 4096), audio.SampleRate,
                        vm.ExerciseCard.Midi, new Dsp.ChordVerifyOptions(MinSignalRms: .003f, RequirePitchClasses: true));
                    Assert.True(chord.IsMatch, $"{previous}: {chord}");
                    vm.SkipExerciseCardCommand.Execute(null);
                    Assert.NotEqual(previous, vm.SprintPrompt);
                }
                vm.PlayChordCues = false;
                Assert.All(audio.RenderSilence(2048), x => Assert.Equal(0f, x));
                Assert.False(new SettingsService(dataDir).Load().PlayChordCues);
                vm.PlayChordCues = true;
                Assert.Contains(audio.RenderSilence(4096), x => Math.Abs(x) > .001f);
                await Task.Delay(150);
                Assert.Equal(0, vm.SprintHits);
                for (int misses = 1; misses <= 5; misses++)
                {
                    var lastScore = vm.ExerciseScore;
                    audio.Strum([40]);
                    for (int i = 0; i < 100 && lastScore == vm.ExerciseScore; i++) await Task.Delay(20);
                    Assert.NotEqual(lastScore, vm.ExerciseScore);
                    Assert.Equal(misses == 5, vm.ShowSprintHint);
                }
                win.UpdateLayout();
                Assert.Same(vm.ExerciseCard, win.GetVisualDescendants().OfType<ChordDiagram>().Single(b => b.IsEffectivelyVisible).Card);
                Assert.True(vm.ExerciseMistake);
                Assert.Equal(0, vm.SprintHits);
                audio.Strum(vm.ExerciseCard.Midi);
                for (int i = 0; i < 100 && vm.SprintHits == 0; i++) await Task.Delay(20);
                Assert.Equal(1, vm.SprintHits);
                Assert.False(vm.ShowSprintHint);
                Assert.Contains(audio.RenderSilence(4096), x => Math.Abs(x) > .001f);
                clock.Seconds = 59;
                for (int i = 0; i < 100 && vm.ExerciseStep != "0:01"; i++) await Task.Delay(20);
                Assert.Equal("0:01", vm.ExerciseStep);
                Assert.True(vm.ExerciseRunning);
                clock.Seconds = 60;
                for (int i = 0; i < 100 && !vm.ExerciseComplete; i++) await Task.Delay(20);
                Assert.Equal("0:00", vm.ExerciseStep);
                Assert.False(audio.IsRunning);
                Assert.Equal(1, new SettingsService(dataDir).Load().BestChordsPerMinute);
                vm.ToggleExerciseCommand.Execute(null);
                Assert.Equal(0, vm.SprintHits);
                Assert.Equal("1:00", vm.ExerciseStep);
                vm.ToggleExerciseCommand.Execute(null);
                Assert.True(vm.ExerciseComplete);
                Assert.Contains("досрочно", vm.ExerciseFeedback);
                Assert.Equal(1, vm.SprintBest);
                vm.ToggleExerciseCommand.Execute(null);
                vm.Navigate("Library");
                Assert.False(audio.IsRunning);
                Assert.False(vm.ExerciseRunning);
                Assert.Equal("?", vm.SprintPrompt);
            }
            finally { win.Close(); }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dataDir, recursive: true);
        }
    }

    private sealed class LiveInputBackend : IAudioBackend
    {
        private IAudioProcessor? _processor;
        private long _position;
        public AudioBackendType BackendType => AudioBackendType.File;
        public int SampleRate => 44100;
        public double ReportedLatencyMs => 0;
        public bool IsRunning => _processor is not null;
        public int StartCount { get; private set; }
        public IReadOnlyList<AudioDeviceInfo> ListDevices() => [];
        public void Start(AudioConfig config, IAudioProcessor processor)
        {
            _processor = processor;
            StartCount++;
        }
        public void Stop() => _processor = null;
        public void Dispose() => Stop();

        public float[] RenderSilence(int frames)
        {
            var output = new float[frames * 2];
            _processor!.Process(new float[frames], output, _position);
            _position += frames;
            return output;
        }

        public void Strum(int[] midi)
        {
            var input = SyntheticGuitar.RenderChord(midi, .45, new GuitarRenderOptions(SampleRate: SampleRate));
            _processor!.Process(input, new float[input.Length * 2], _position);
            _position += input.Length;
        }

        public float[] Render()
        {
            var input = new float[4096];
            var output = new float[input.Length * 2];
            for (int i = 0; i < input.Length; i++)
                input[i] = 0.2f * MathF.Sin(2 * MathF.PI * 110 * (_position + i) / SampleRate);
            _processor!.Process(input, output, _position);
            _position += input.Length;
            return output;
        }
    }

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
                    var switchFace = Assert.IsType<StudioHardware>(button.Content);
                    var transition = Assert.IsType<DoubleTransition>(Assert.Single(switchFace.Transitions!));
                    Assert.Equal(StudioHardware.PressDepthProperty, transition.Property);
                    bool before = switchFace.Active;
                    win.MouseDown(center, MouseButton.Left);
                    Assert.True(button.IsPressed);
                    Assert.Equal(1d, switchFace.GetBaseValue(StudioHardware.PressDepthProperty).Value);
                    Assert.Equal(before, switchFace.Active);
                    win.MouseUp(center, MouseButton.Left);
                    Assert.False(button.IsPressed);
                    Assert.Equal(0d, switchFace.GetBaseValue(StudioHardware.PressDepthProperty).Value);
                    Assert.NotEqual(before, switchFace.Active);
                    Assert.False(vm.CatalogOpen);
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
                bool compressorWasOn = vm.Pedals[0].Compressor;
                ClickSwitch(vm.Pedals[0].ToggleCompressorCommand);
                Assert.NotEqual(compressorWasOn, vm.Pedals[0].Compressor);

                var effectSwitch = studio.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.Command == vm.Pedals[1].ToggleCommand && b.Classes.Contains("stomp"));
                Assert.True(effectSwitch.Focus());
                win.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
                win.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
                Assert.False(vm.Pedals[1].Enabled);
                Assert.False(vm.IsPreviewPlaying);
                vm.Pedals[1].Toggle();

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
                var shade = studio.FindControl<Border>("CatalogShade")!;
                var targets = studio.FindControl<ItemsControl>("CatalogDropTargets")!;
                var dropMark = studio.FindControl<Border>("DropMark")!;
                var flanger = InCatalog(PedalModel.Flanger);
                win.MouseDown(flanger, MouseButton.Left);
                Assert.False(shade.IsVisible);
                win.MouseMove(OnBoard(1));
                win.UpdateLayout();
                Assert.True(shade.IsVisible);
                Assert.True(targets.IsVisible);
                Assert.Equal(5, targets.ItemCount);
                Assert.True(dropMark.IsVisible);
                win.MouseUp(OnBoard(1), MouseButton.Left);
                Assert.False(shade.IsVisible);
                Assert.False(targets.IsVisible);
                Assert.False(dropMark.IsVisible);
                Assert.Equal(PedalModel.Flanger, vm.Pedals[1].Option.Model);

                win.MouseDown(flanger, MouseButton.Left);
                win.MouseMove(OnBoard(3));
                Assert.True(shade.IsVisible);
                win.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                win.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                Assert.False(shade.IsVisible);
                Assert.False(targets.IsVisible);
                win.MouseUp(OnBoard(3), MouseButton.Left);
                Assert.NotEqual(PedalModel.Flanger, vm.Pedals[3].Option.Model);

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
            using var audio = new LiveInputBackend();
            using var vm = new MainWindowViewModel(tempDir, chartsDir, _ => audio);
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
                Assert.True(vm.IsTunerRunning);
                Assert.True(audio.IsRunning);
                Assert.Equal(Tuning.DropD, vm.SelectedTunerPreset);
                Assert.Equal("D2", vm.GuidedStrings[0].TargetNoteName);
                foreach (string screen in new[] { "Tuner", "ToneStudio", "Settings", "Calibration" })
                {
                    vm.Navigate(screen);
                    win.UpdateLayout();
                    using var frame = win.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                }
                Assert.Equal(1, audio.StartCount);
                Assert.False(audio.IsRunning);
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
            using var audio = new LiveInputBackend();
            using var vm = new MainWindowViewModel(tempDir, chartsDir, _ => audio);
            var win = new MainWindow { DataContext = vm, Width = 1280, Height = 780 };
            win.Show();

            // 1. Library screen
            Assert.True(vm.IsLibraryVisible);
            Assert.NotEmpty(vm.Songs);
            SaveWindowScreenshot(win, Path.Combine(screenshotsDir, "library.png"));

            vm.Navigate("Exercises");
            Assert.True(vm.IsExercisesVisible);
            SaveWindowScreenshot(win, Path.Combine(screenshotsDir, "exercises.png"));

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
            vm.LiveCombo = 14;
            vm.LiveMisses = 2;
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
            repo.RecordResult(id, dummyResult with { AccuracyPercent = 100.0 }, "Demo");

            // Simulate a demo saved by an older build.
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
            {
                connection.Open();
                using var legacy = connection.CreateCommand();
                legacy.CommandText = """
                    INSERT INTO HighScores (SongId, Score, AccuracyPercent, MaxCombo, Stars, Mode, PlayedUtc)
                    SELECT SongId, 50000, 100, 100, 5, 'Demo', PlayedUtc FROM HighScores WHERE Mode = 'Guitar'
                    """;
                Assert.Equal(1, legacy.ExecuteNonQuery());
            }

            var songs = repo.GetAllSongs("Ode");
            Assert.Single(songs);
            Assert.Equal(9750, songs[0].BestScore);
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
