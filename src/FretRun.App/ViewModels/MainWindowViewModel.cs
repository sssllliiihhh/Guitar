// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FretRun.App.Services;
using FretRun.Audio;
using FretRun.Core;
using FretRun.Dsp;
using FretRun.Engine;
using FretRun.Import;
using FretRun.Synth;

namespace FretRun.App.ViewModels;

public sealed record MeasureHeatmapItem(int MeasureNumber, string Label, double AccuracyPercent, string ColorHex);
public sealed record TunerStringItem(int StringNumber, string NoteName, int TargetMidi);

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly SettingsService _settingsService;
    private readonly LibraryRepository _library;
    private readonly AppSettings _settings;

    private IAudioBackend? _activeBackend;
    private GameSession? _session;
    private CancellationTokenSource? _sessionUiCts;

    // Live tuner / audio test resources
    private IAudioBackend? _tunerBackend;
    private SpscRingBuffer? _tunerRing;
    private TunerEngine? _tunerEngine;
    private CancellationTokenSource? _tunerCts;

    // Video calibration state
    private DateTime _lastFlashUtc;
    private readonly List<double> _videoOffsetsMs = [];
    private DispatcherTimer? _flashTimer;

    public MainWindowViewModel() : this(null, null)
    {
    }

    public MainWindowViewModel(string? customDataDir, string? customChartsDir = null)
    {
        if (Avalonia.Controls.Design.IsDesignMode)
        {
            _settingsService = new SettingsService(Path.GetTempPath());
            _settings = new AppSettings();
            _library = new LibraryRepository(Path.Combine(Path.GetTempPath(), "fretrun_design_preview.db"));
            Songs.Add(new LibrarySongEntry("1", "Ode to Joy", "Ludwig van Beethoven", "", "alphaTex", "E Standard", 32, 4800, 96.5, 5));
            Songs.Add(new LibrarySongEntry("2", "Campfire Chords (Em - C - G - D)", "FretRun Exercises", "", "alphaTex", "E Standard", 28, 3200, 91.0, 4));
            SelectedSong = Songs[0];
            UpdateTuningStrings();
            return;
        }

        _settingsService = new SettingsService(customDataDir);
        _settings = _settingsService.Load();

        string? dbPath = customDataDir is not null ? Path.Combine(customDataDir, "fretrun.db") : null;
        _library = new LibraryRepository(dbPath);

        string chartsDir = customChartsDir ?? ResolveChartsDirectory();
        _library.SeedBuiltinCharts(chartsDir);

        LoadSettingsIntoProperties();
        RefreshDevices();
        RefreshLibrary();
        UpdateTuningStrings();
    }

    // --- Navigation ---
    [ObservableProperty] private string _activeScreen = "Library";
    public bool IsLibraryVisible => ActiveScreen == "Library";
    public bool IsPlayVisible => ActiveScreen == "Play";
    public bool IsResultsVisible => ActiveScreen == "Results";
    public bool IsTunerVisible => ActiveScreen == "Tuner";
    public bool IsCalibrationVisible => ActiveScreen == "Calibration";
    public bool IsSettingsVisible => ActiveScreen == "Settings";

    partial void OnActiveScreenChanged(string value)
    {
        OnPropertyChanged(nameof(IsLibraryVisible));
        OnPropertyChanged(nameof(IsPlayVisible));
        OnPropertyChanged(nameof(IsResultsVisible));
        OnPropertyChanged(nameof(IsTunerVisible));
        OnPropertyChanged(nameof(IsCalibrationVisible));
        OnPropertyChanged(nameof(IsSettingsVisible));
    }

    [ObservableProperty] private string _statusMessage = "Готов к игре. Выберите песню или запустите демо-режим.";

    // --- Library ---
    public ObservableCollection<LibrarySongEntry> Songs { get; } = [];
    public ObservableCollection<TrackSummary> SelectedSongTracks { get; } = [];

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private LibrarySongEntry? _selectedSong;
    [ObservableProperty] private TrackSummary? _selectedTrack;
    [ObservableProperty] private int _selectedDifficultyLevel = 5;
    [ObservableProperty] private bool _useDynamicDifficulty;
    [ObservableProperty] private bool _useWaitMode;

    partial void OnSearchQueryChanged(string value) => RefreshLibrary();

    partial void OnSelectedSongChanged(LibrarySongEntry? value)
    {
        SelectedSongTracks.Clear();
        if (value is null || !File.Exists(value.SourcePath))
        {
            return;
        }

        try
        {
            var info = TabImporter.InspectFile(value.SourcePath);
            foreach (var t in info.Tracks)
            {
                SelectedSongTracks.Add(t);
            }

            SelectedTrack = SelectedSongTracks.FirstOrDefault(t => !t.IsPercussion && t.IsStringed)
                ?? SelectedSongTracks.FirstOrDefault();
        }
        catch
        {
            // Keep track list empty if file disappeared.
        }
    }

    // --- Play Screen ---
    [ObservableProperty] private string _playingTitle = "—";
    [ObservableProperty] private string _playingArtist = "";
    [ObservableProperty] private string _playingModeLabel = "";
    [ObservableProperty] private int _liveScore;
    [ObservableProperty] private int _liveCombo;
    [ObservableProperty] private int _liveMultiplier = 1;
    [ObservableProperty] private double _liveAccuracy = 100.0;
    [ObservableProperty] private double _playbackSpeed = 1.0;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private bool _metronomeEnabled = true;
    [ObservableProperty] private bool _riffRepeaterEnabled;
    [ObservableProperty] private int _repeaterLoops;
    [ObservableProperty] private Section? _selectedSection;
    public ObservableCollection<Section> CurrentSongSections { get; } = [];

    public Song? CurrentSong { get; private set; }
    public GameSession? ActiveSession => _session;

    public event Action<Song, IReadOnlyList<ChartEvent>>? SongLoadedForHighway;
    public event Action<JudgeEvent>? JudgeEventReceived;
    public event Action<GameSession>? SessionStarted;
    public event Action? SessionStopped;

    partial void OnPlaybackSpeedChanged(double value)
    {
        _session?.SetSpeed(value);
    }

    // --- Results Screen ---
    [ObservableProperty] private SessionResult? _lastResult;
    [ObservableProperty] private string _starsDisplay = "☆☆☆☆☆";
    [ObservableProperty] private string _weakestSectionHint = "";
    public ObservableCollection<MeasureHeatmapItem> MeasureHeatmap { get; } = [];
    public ObservableCollection<SectionStats> ResultSections { get; } = [];

    // --- Tuner Screen ---
    public IReadOnlyList<Tuning> TuningPresets => Tuning.Presets;
    [ObservableProperty] private Tuning _selectedTunerPreset = Tuning.EStandard;
    [ObservableProperty] private int _tunerCapo;
    [ObservableProperty] private string _tunerNote = "--";
    [ObservableProperty] private string _tunerHzText = "0.00 Hz";
    [ObservableProperty] private string _tunerCentsText = "0.0 c";
    [ObservableProperty] private double _tunerCentsValue;
    [ObservableProperty] private double _tunerMeterProgress = 50.0; // 0..100 (50 = in tune)
    [ObservableProperty] private string _tunerStatusText = "Нажмите «Включить тюнер»";
    [ObservableProperty] private bool _isTunerRunning;
    public ObservableCollection<TunerStringItem> TunerStrings { get; } = [];

    partial void OnSelectedTunerPresetChanged(Tuning value) => UpdateTuningStrings();
    partial void OnTunerCapoChanged(int value) => UpdateTuningStrings();

    // --- Calibration Screen ---
    [ObservableProperty] private double _inputLatencyOffsetMs;
    [ObservableProperty] private double _videoLatencyOffsetMs;
    [ObservableProperty] private bool _isFlashActive;
    [ObservableProperty] private string _calibrationStatus = "Подстройте задержку вручную или пройдите тест вспышек.";

    // --- Audio Settings Screen ---
    public IReadOnlyList<AudioBackendType> AvailableBackends { get; } =
        [AudioBackendType.WasapiShared, AudioBackendType.WasapiExclusive, AudioBackendType.Asio];
    public IReadOnlyList<int> AvailableSampleRates { get; } = [44100, 48000, 96000];
    public IReadOnlyList<int> AvailableBufferSizes { get; } = [64, 128, 256, 512];
    public IReadOnlyList<DifficultyPreset> AvailableTimingPresets { get; } =
        [DifficultyPreset.Beginner, DifficultyPreset.Normal, DifficultyPreset.Hardcore];

    public ObservableCollection<AudioDeviceInfo> AudioDevices { get; } = [];
    [ObservableProperty] private AudioBackendType _selectedAudioBackend = AudioBackendType.WasapiShared;
    [ObservableProperty] private AudioDeviceInfo? _selectedAudioDevice;
    [ObservableProperty] private int _inputChannel;
    [ObservableProperty] private int _sampleRate = 48000;
    [ObservableProperty] private int _bufferFrames = 128;
    [ObservableProperty] private DifficultyPreset _selectedTimingPreset = DifficultyPreset.Normal;
    [ObservableProperty] private bool _forgiveOctaves;
    [ObservableProperty] private float _metronomeVolume = 0.45f;
    [ObservableProperty] private bool _backingEnabled = true;
    [ObservableProperty] private float _backingVolume = 0.65f;
    [ObservableProperty] private string _soundFontPath = string.Empty;
    [ObservableProperty] private double _testInputLevel;
    [ObservableProperty] private bool _isAudioTesting;

    // --- Navigation Commands ---
    [RelayCommand]
    public void Navigate(string screen)
    {
        if (ActiveScreen == "Play" && screen != "Play")
        {
            StopGameplay(showResults: false);
        }

        if (ActiveScreen == "Tuner" && screen != "Tuner")
        {
            StopTuner();
        }

        if (ActiveScreen == "Calibration" && screen != "Calibration")
        {
            StopVideoCalibration();
        }

        ActiveScreen = screen;
    }

    // --- Library Commands ---
    [RelayCommand]
    public void RefreshLibrary()
    {
        var list = _library.GetAllSongs(SearchQuery);
        string? prevId = SelectedSong?.Id;
        Songs.Clear();
        foreach (var s in list)
        {
            Songs.Add(s);
        }

        SelectedSong = Songs.FirstOrDefault(s => s.Id == prevId) ?? Songs.FirstOrDefault();
    }

    public void ImportTabFile(string filePath)
    {
        if (!TabImporter.IsSupportedFile(filePath))
        {
            StatusMessage = $"Неподдерживаемый формат: {Path.GetExtension(filePath)}";
            return;
        }

        try
        {
            var entry = _library.ImportAndRegisterFile(filePath);
            RefreshLibrary();
            SelectedSong = Songs.FirstOrDefault(s => s.Id == entry.Id);
            StatusMessage = $"Импортировано: {entry.Title} ({entry.Artist})";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Ошибка импорта: {ex.Message}";
        }
    }

    [RelayCommand]
    public void OpenSongsterrSearch()
    {
        string q = !string.IsNullOrWhiteSpace(SearchQuery)
            ? SearchQuery
            : (SelectedSong?.Title ?? string.Empty);
        BrowserHelper.OpenSongsterrSearch(q);
        StatusMessage = "Открыт поиск Songsterr в системном браузере.";
    }

    [RelayCommand]
    public void PlaySelectedWithGuitar() => StartSong(demoMode: false, repeater: null);

    [RelayCommand]
    public void PlaySelectedDemo() => StartSong(demoMode: true, repeater: null);

    public void StartSong(bool demoMode, RiffRepeaterConfig? repeater)
    {
        if (SelectedSong is null || !File.Exists(SelectedSong.SourcePath))
        {
            StatusMessage = "Выберите песню в библиотеке.";
            return;
        }

        StopTuner();
        StopGameplay(showResults: false);

        try
        {
            int? trackIdx = SelectedTrack?.Index;
            var song = TabImporter.LoadFromFile(SelectedSong.SourcePath, trackIdx, generateBackingMidi: true);
            CurrentSong = song;

            CurrentSongSections.Clear();
            foreach (var sec in song.Sections)
            {
                CurrentSongSections.Add(sec);
            }

            SelectedSection = repeater is { Enabled: true }
                ? song.Sections.FirstOrDefault(s => Math.Abs(s.StartSec - repeater.LoopStartSec) < 0.1) ?? song.Sections.FirstOrDefault()
                : song.Sections.FirstOrDefault();

            PlayingTitle = song.Title;
            PlayingArtist = $"{song.Artist} • {song.TrackName} • {song.Tuning.Name}";
            PlayingModeLabel = demoMode ? "ДЕМО (синтетическая гитара)" : $"LIVE ({SelectedAudioBackend})";
            RiffRepeaterEnabled = repeater?.Enabled ?? false;
            PlaybackSpeed = repeater is { Enabled: true } ? repeater.InitialSpeed : 1.0;
            IsPaused = false;
            LiveScore = 0;
            LiveCombo = 0;
            LiveMultiplier = 1;
            LiveAccuracy = 100.0;
            RepeaterLoops = 0;

            SaveSettingsInternal();

            IAudioBackend backend;
            if (demoMode)
            {
                float[] demoBuf = DemoGuitarSynth.RenderDemoPerformance(song, SampleRate, PlaybackSpeed);
                backend = new FileBackend(demoBuf, SampleRate, realTimePacing: true);
            }
            else
            {
                backend = AudioBackendFactory.Create(SelectedAudioBackend);
            }

            var judgeOpt = _settings.ToJudgeOptions() with { WaitMode = UseWaitMode };
            var sessionCfg = new SessionConfig(
                _settings.ToAudioConfig(),
                judgeOpt,
                Speed: PlaybackSpeed,
                DifficultyLevel: SelectedDifficultyLevel,
                DynamicDifficulty: UseDynamicDifficulty,
                MetronomeEnabled: MetronomeEnabled,
                MetronomeVolume: MetronomeVolume,
                BackingEnabled: BackingEnabled,
                BackingVolume: BackingVolume,
                SoundFontPath: string.IsNullOrWhiteSpace(SoundFontPath) ? null : SoundFontPath,
                RiffRepeater: repeater);

            _activeBackend = backend;
            _session = new GameSession(song, sessionCfg, backend);

            ActiveScreen = "Play";
            SongLoadedForHighway?.Invoke(song, _session.ActiveEvents);

            _session.Start();
            SessionStarted?.Invoke(_session);

            _sessionUiCts = new CancellationTokenSource();
            _ = PumpSessionEventsAsync(_session, _sessionUiCts.Token, SelectedSong.Id, demoMode ? "Demo" : "Guitar");
            StatusMessage = $"Игра: {song.Title}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не удалось запустить аудиосессию: {ex.Message}";
            StopGameplay(showResults: false);
        }
    }

    private async Task PumpSessionEventsAsync(GameSession session, CancellationToken token, string songId, string mode)
    {
        try
        {
            while (!token.IsCancellationRequested && session.IsRunning)
            {
                while (session.Events.TryRead(out var ev))
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        LiveScore = session.Judge.Score;
                        LiveCombo = ev.Combo;
                        LiveMultiplier = ev.Multiplier;
                        var snap = session.Judge.BuildResultSnapshot();
                        LiveAccuracy = snap.AccuracyPercent;
                        RepeaterLoops = session.RepeaterLoopsCompleted;
                        PlaybackSpeed = session.CurrentSpeed;
                        JudgeEventReceived?.Invoke(ev);
                    });
                }

                await Task.Delay(16, token);
            }

            if (!token.IsCancellationRequested && !session.IsRunning)
            {
                Dispatcher.UIThread.Post(() => FinishAndShowResults(songId, mode));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    public void TogglePause()
    {
        if (_session is null)
        {
            return;
        }

        IsPaused = !IsPaused;
        _session.SetPaused(IsPaused);
    }

    [RelayCommand]
    public void RestartSong()
    {
        bool wasDemo = PlayingModeLabel.StartsWith("ДЕМО", StringComparison.Ordinal);
        RiffRepeaterConfig? rr = RiffRepeaterEnabled && SelectedSection is not null
            ? new RiffRepeaterConfig(true, SelectedSection.StartSec, SelectedSection.EndSec, PlaybackSpeed)
            : null;
        StartSong(wasDemo, rr);
    }

    [RelayCommand]
    public void ToggleRiffRepeater()
    {
        if (SelectedSection is null)
        {
            return;
        }

        RiffRepeaterEnabled = !RiffRepeaterEnabled;
        RestartSong();
    }

    [RelayCommand]
    public void FinishSessionNow()
    {
        if (SelectedSong is not null)
        {
            bool wasDemo = PlayingModeLabel.StartsWith("ДЕМО", StringComparison.Ordinal);
            FinishAndShowResults(SelectedSong.Id, wasDemo ? "Demo" : "Guitar");
        }
        else
        {
            StopGameplay(showResults: false);
            ActiveScreen = "Library";
        }
    }

    private void FinishAndShowResults(string songId, string mode)
    {
        var result = StopGameplay(showResults: true);
        if (result is null)
        {
            return;
        }

        _library.RecordResult(songId, result, mode);
        RefreshLibrary();
        PopulateResultsScreen(result);
        ActiveScreen = "Results";
    }

    public SessionResult? StopGameplay(bool showResults)
    {
        _sessionUiCts?.Cancel();
        _sessionUiCts?.Dispose();
        _sessionUiCts = null;

        SessionResult? result = null;
        if (_session is not null)
        {
            result = _session.Stop();
            _session.Dispose();
            _session = null;
        }

        _activeBackend?.Dispose();
        _activeBackend = null;
        SessionStopped?.Invoke();
        return showResults ? result : null;
    }

    public void PopulateResultsScreen(SessionResult result)
    {
        LastResult = result;
        StarsDisplay = new string('★', Math.Clamp(result.Stars, 0, 5)) + new string('☆', 5 - Math.Clamp(result.Stars, 0, 5));

        MeasureHeatmap.Clear();
        foreach (var m in result.Measures)
        {
            string col = m.AccuracyPercent >= 90 ? "#16A34A"
                : m.AccuracyPercent >= 70 ? "#D97706"
                : "#DC2626";
            MeasureHeatmap.Add(new MeasureHeatmapItem(m.MeasureIndex + 1, $"T{m.MeasureIndex + 1} ({m.AccuracyPercent:F0}%)", m.AccuracyPercent, col));
        }

        ResultSections.Clear();
        foreach (var s in result.Sections)
        {
            ResultSections.Add(s);
        }

        WeakestSectionHint = result.WeakestSection is not null
            ? $"Слабая секция: «{result.WeakestSection.SectionName}» ({result.WeakestSection.AccuracyPercent:F0}%). Рекомендуется потренировать в Riff Repeater на 75% скорости."
            : "Отличный результат!";
    }

    [RelayCommand]
    public void PracticeWeakestSection()
    {
        var weak = LastResult?.WeakestSection;
        if (weak is null || SelectedSong is null)
        {
            ActiveScreen = "Library";
            return;
        }

        var rr = new RiffRepeaterConfig(
            Enabled: true,
            LoopStartSec: weak.StartSec,
            LoopEndSec: weak.EndSec,
            InitialSpeed: 0.75,
            SpeedStep: 0.05,
            MaxSpeed: 1.0,
            AccuracyToAdvancePct: 90.0);

        bool wasDemo = PlayingModeLabel.StartsWith("ДЕМО", StringComparison.Ordinal);
        StartSong(wasDemo, rr);
    }

    // --- Tuner Commands ---
    private void UpdateTuningStrings()
    {
        TunerStrings.Clear();
        for (int i = 0; i < SelectedTunerPreset.StringCount; i++)
        {
            int midi = SelectedTunerPreset.GetMidi(i, 0) + TunerCapo;
            int num = SelectedTunerPreset.ToDisplayStringNumber(i);
            TunerStrings.Add(new TunerStringItem(num, MusicTheory.MidiToNoteName(midi), midi));
        }
    }

    [RelayCommand]
    public void ToggleTuner()
    {
        if (IsTunerRunning)
        {
            StopTuner();
        }
        else
        {
            StartTuner();
        }
    }

    private void StartTuner()
    {
        StopTuner();
        try
        {
            SaveSettingsInternal();
            _tunerBackend = AudioBackendFactory.Create(SelectedAudioBackend);
            _tunerRing = new SpscRingBuffer(65536);
            _tunerBackend.Start(_settings.ToAudioConfig(), new TunerCaptureProcessor(_tunerRing, lvl =>
            {
                TestInputLevel = Math.Clamp(lvl * 100.0, 0.0, 100.0);
            }));
            _tunerEngine = new TunerEngine(_tunerBackend.SampleRate, 4096);
            _tunerCts = new CancellationTokenSource();
            IsTunerRunning = true;
            TunerStatusText = "Слушаю гитару...";

            var token = _tunerCts.Token;
            _ = Task.Run(async () =>
            {
                float[] chunk = new float[512];
                while (!token.IsCancellationRequested && _tunerRing is not null && _tunerEngine is not null)
                {
                    int read = _tunerRing.Read(chunk);
                    if (read > 0)
                    {
                        _tunerEngine.PushSamples(chunk.AsSpan(0, read));
                        var r = _tunerEngine.Analyze();
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (r.HasSignal)
                            {
                                TunerNote = r.NoteName;
                                TunerHzText = $"{r.Hz:F2} Hz";
                                TunerCentsText = $"{r.Cents:+0.0;-0.0} c";
                                TunerCentsValue = r.Cents;
                                TunerMeterProgress = Math.Clamp(50.0 + r.Cents, 0.0, 100.0);
                                TunerStatusText = MathF.Abs(r.Cents) <= 3.5f ? "В СТРОЕ ✓" : (r.Cents < 0 ? "НИЖЕ — подтяните ↑" : "ВЫШЕ — ослабьте ↓");
                            }
                            else
                            {
                                TunerStatusText = $"Нет сигнала ({r.RmsDb:F0} dB)";
                            }
                        });
                    }

                    await Task.Delay(25, token);
                }
            }, token);
        }
        catch (Exception ex)
        {
            TunerStatusText = $"Ошибка устройства: {ex.Message}";
            StopTuner();
        }
    }

    public void StopTuner()
    {
        IsTunerRunning = false;
        IsAudioTesting = false;
        _tunerCts?.Cancel();
        _tunerCts?.Dispose();
        _tunerCts = null;
        _tunerBackend?.Stop();
        _tunerBackend?.Dispose();
        _tunerBackend = null;
        _tunerRing = null;
        _tunerEngine = null;
    }

    // --- Calibration Commands ---
    [RelayCommand]
    public void StartVideoCalibration()
    {
        StopVideoCalibration();
        _videoOffsetsMs.Clear();
        CalibrationStatus = "Нажимайте ПРОБЕЛ в момент вспышки (8 раз)...";
        _flashTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
        _flashTimer.Tick += (_, _) =>
        {
            _lastFlashUtc = DateTime.UtcNow;
            IsFlashActive = true;
            DispatcherTimer.RunOnce(() => IsFlashActive = false, TimeSpan.FromMilliseconds(120));
        };
        _flashTimer.Start();
    }

    public void RecordVideoCalibrationTap()
    {
        if (_flashTimer is null || _lastFlashUtc == default)
        {
            return;
        }

        double deltaMs = (DateTime.UtcNow - _lastFlashUtc).TotalMilliseconds;
        if (deltaMs is >= -150 and <= 350)
        {
            _videoOffsetsMs.Add(deltaMs);
            CalibrationStatus = $"Замер {_videoOffsetsMs.Count}/8: {deltaMs:F1} мс";
            if (_videoOffsetsMs.Count >= 8)
            {
                _videoOffsetsMs.Sort();
                double median = _videoOffsetsMs[_videoOffsetsMs.Count / 2];
                VideoLatencyOffsetMs = Math.Round(median, 1);
                SaveSettings();
                StopVideoCalibration();
                CalibrationStatus = $"Готово! Задержка видео: {VideoLatencyOffsetMs:F1} мс сохранена.";
            }
        }
    }

    [RelayCommand]
    public void StopVideoCalibration()
    {
        _flashTimer?.Stop();
        _flashTimer = null;
        IsFlashActive = false;
    }

    // --- Audio Settings Commands ---
    [RelayCommand]
    public void RefreshDevices()
    {
        AudioDevices.Clear();
        foreach (var d in AudioBackendFactory.ListAllDevices())
        {
            AudioDevices.Add(d);
        }

        SelectedAudioDevice = AudioDevices.FirstOrDefault(d => d.Id == _settings.AudioDeviceId)
            ?? AudioDevices.FirstOrDefault(d => d.Backend == SelectedAudioBackend)
            ?? AudioDevices.FirstOrDefault();
    }

    [RelayCommand]
    public void ToggleAudioInputTest()
    {
        if (IsAudioTesting)
        {
            StopTuner();
            return;
        }

        IsAudioTesting = true;
        StartTuner();
    }

    [RelayCommand]
    public void SaveSettings()
    {
        SaveSettingsInternal();
        StatusMessage = "Настройки сохранены.";
    }

    private void LoadSettingsIntoProperties()
    {
        SelectedAudioBackend = _settings.AudioBackend;
        InputChannel = _settings.InputChannel;
        SampleRate = _settings.SampleRate;
        BufferFrames = _settings.BufferFrames;
        InputLatencyOffsetMs = _settings.InputLatencyOffsetMs;
        VideoLatencyOffsetMs = _settings.VideoLatencyOffsetMs;
        SelectedTimingPreset = _settings.TimingPreset;
        SelectedDifficultyLevel = _settings.DifficultyLevel;
        UseDynamicDifficulty = _settings.DynamicDifficulty;
        UseWaitMode = _settings.WaitMode;
        ForgiveOctaves = _settings.ForgiveOctaves;
        MetronomeEnabled = _settings.MetronomeEnabled;
        MetronomeVolume = _settings.MetronomeVolume;
        BackingEnabled = _settings.BackingEnabled;
        BackingVolume = _settings.BackingVolume;
        SoundFontPath = _settings.SoundFontPath ?? string.Empty;
    }

    private void SaveSettingsInternal()
    {
        _settings.AudioBackend = SelectedAudioBackend;
        _settings.AudioDeviceId = SelectedAudioDevice?.Id;
        _settings.InputChannel = InputChannel;
        _settings.SampleRate = SampleRate;
        _settings.BufferFrames = BufferFrames;
        _settings.InputLatencyOffsetMs = InputLatencyOffsetMs;
        _settings.VideoLatencyOffsetMs = VideoLatencyOffsetMs;
        _settings.TimingPreset = SelectedTimingPreset;
        _settings.DifficultyLevel = SelectedDifficultyLevel;
        _settings.DynamicDifficulty = UseDynamicDifficulty;
        _settings.WaitMode = UseWaitMode;
        _settings.ForgiveOctaves = ForgiveOctaves;
        _settings.MetronomeEnabled = MetronomeEnabled;
        _settings.MetronomeVolume = MetronomeVolume;
        _settings.BackingEnabled = BackingEnabled;
        _settings.BackingVolume = BackingVolume;
        _settings.SoundFontPath = string.IsNullOrWhiteSpace(SoundFontPath) ? null : SoundFontPath;
        _settingsService.Save(_settings);
    }

    private static string ResolveChartsDirectory()
    {
        string nextToExe = Path.Combine(AppContext.BaseDirectory, "charts");
        if (Directory.Exists(nextToExe))
        {
            return nextToExe;
        }

        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "charts"));
        return Directory.Exists(repoRoot) ? repoRoot : nextToExe;
    }

    public void Dispose()
    {
        StopGameplay(showResults: false);
        StopTuner();
        StopVideoCalibration();
    }

    private sealed class TunerCaptureProcessor(SpscRingBuffer ring, Action<float> onPeak) : IAudioProcessor
    {
        public void Process(ReadOnlySpan<float> input, Span<float> output, long samplePos)
        {
            ring.Write(input);
            output.Clear();
            float peak = 0f;
            for (int i = 0; i < input.Length; i++)
            {
                float a = MathF.Abs(input[i]);
                if (a > peak) peak = a;
            }

            onPeak(peak);
        }
    }
}
