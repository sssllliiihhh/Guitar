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

namespace FretRun.App.ViewModels;

public sealed record MeasureHeatmapItem(int MeasureNumber, string Label, double AccuracyPercent, string ColorHex);

public sealed record GuidedStringViewItem(
    int StringIndex,
    int DisplayStringNumber,
    string TargetNoteName,
    string TargetHzText,
    StringTuneState State,
    string BackgroundHex,
    string StatusGlyph);

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly SettingsService _settingsService;
    private readonly LibraryRepository _library;
    private readonly AppSettings _settings;
    private readonly Func<AudioBackendType, IAudioBackend> _createLiveMonitorBackend;

    private IAudioBackend? _activeBackend;
    private GameSession? _session;
    private CancellationTokenSource? _sessionUiCts;
    private string? _sessionSongId;

    // Live tuner / jam rig / audio test resources
    private IAudioBackend? _liveMonitorBackend;
    private IDisposable? _asioPanelHandle;
    private GuitarAmpEngine? _liveAmpEngine;
    private GuidedTunerController _guidedTuner = new(Tuning.EStandard);
    private CancellationTokenSource? _tunerCts;
    private bool _suppressToneSync;
    private GuitarTonePreset? _songStudioTone;

    // Video calibration state
    private DateTime _lastFlashUtc;
    private readonly List<double> _videoOffsetsMs = [];
    private DispatcherTimer? _flashTimer;

    // Song preview player (listen to any song live through the AmpliTube amp+pedals+cab!)
    private readonly SongPreviewPlayer _previewPlayer = new(48000);
    private DispatcherTimer? _previewTimer;
    private bool _updatingPreviewSlider;
    private bool _resumePreviewAfterScrub;

    public MainWindowViewModel() : this(null, null)
    {
    }

    public MainWindowViewModel(string? customDataDir, string? customChartsDir = null,
        Func<AudioBackendType, IAudioBackend>? createLiveMonitorBackend = null,
        Func<CancellationToken, Task<(float[] Samples, int SampleRate)>>? captureOutput = null,
        TimeProvider? timeProvider = null)
    {
        _exerciseClock = timeProvider ?? TimeProvider.System;
        _captureOutput = captureOutput ?? SystemAudioCapture.ListenAsync;
        CanMatchSystemAudio = captureOutput is not null || OperatingSystem.IsWindows();
        _createLiveMonitorBackend = createLiveMonitorBackend ?? AudioBackendFactory.Create;
        if (Avalonia.Controls.Design.IsDesignMode)
        {
            _settingsService = new SettingsService(Path.GetTempPath());
            _settings = new AppSettings();
            _library = new LibraryRepository(Path.Combine(Path.GetTempPath(), "fretrun_design_preview.db"));
            Songs.Add(new LibrarySongEntry("1", "Ode to Joy", "Ludwig van Beethoven", "", "alphaTex", "E Standard", 32, 9650, 96.5, 5, true));
            Songs.Add(new LibrarySongEntry("2", "Drop D Power Riff", "FretRun Exercises", "", "alphaTex", "Drop D", 24, 9400, 94.0, 4, true));
            SelectedSong = Songs[0];
            ApplyTonePresetToControls(TonePresetLibrary.CleanSparkle);
            ConfigureGuidedTuner(Tuning.DropD, "Drop D Power Riff");
            return;
        }

        _settingsService = new SettingsService(customDataDir);
        _settings = _settingsService.Load();
        _playChordCues = _settings.PlayChordCues;

        string? dbPath = customDataDir is not null ? Path.Combine(customDataDir, "fretrun.db") : null;
        _library = new LibraryRepository(dbPath);

        string chartsDir = customChartsDir ?? ResolveChartsDirectory();
        _library.SeedBuiltinCharts(chartsDir);

        LoadSettingsIntoProperties();
        ApplyTonePresetToControls(TonePresetLibrary.CleanSparkle);
        RefreshDevices();
        RefreshLibrary();
        if (_selectedSongPreview is null) ConfigureGuidedTuner(Tuning.EStandard, null);
    }

    // --- Navigation ---
    [ObservableProperty] private string _activeScreen = "Library";
    public bool IsLibraryVisible => ActiveScreen == "Library";
    public bool IsPlayVisible => ActiveScreen == "Play";
    public bool IsResultsVisible => ActiveScreen == "Results";
    public bool IsToneStudioVisible => ActiveScreen == "ToneStudio";
    public bool IsFreePlayVisible => ActiveScreen == "FreePlay";
    public bool IsStudioVisible => IsToneStudioVisible || IsFreePlayVisible;
    public bool IsTunerVisible => ActiveScreen == "Tuner";
    public bool IsCalibrationVisible => ActiveScreen == "Calibration";
    public bool IsSettingsVisible => ActiveScreen == "Settings";

    partial void OnActiveScreenChanged(string value)
    {
        ResetAudioMatch();
        OnPropertyChanged(nameof(IsLibraryVisible));
        OnPropertyChanged(nameof(IsExercisesVisible));
        OnPropertyChanged(nameof(IsPlayVisible));
        OnPropertyChanged(nameof(ShowPlayNavigation));
        OnPropertyChanged(nameof(IsResultsVisible));
        OnPropertyChanged(nameof(IsToneStudioVisible));
        OnPropertyChanged(nameof(IsFreePlayVisible));
        OnPropertyChanged(nameof(IsStudioVisible));
        OnPropertyChanged(nameof(IsTunerVisible));
        OnPropertyChanged(nameof(IsCalibrationVisible));
        OnPropertyChanged(nameof(IsSettingsVisible));
    }

    [ObservableProperty] private string _statusMessage = "Выберите песню или перетащите сюда файлы с табулатурами.";

    // --- Library ---
    public ObservableCollection<LibrarySongEntry> Songs { get; } = [];
    public ObservableCollection<TrackSummary> SelectedSongTracks { get; } = [];
    public ObservableCollection<BackingTrackOption> BackingTracks { get; } = [];
    private readonly List<BackingTrackOption> _songTrackOptions = [];
    public bool HasBackingTracks => BackingTracks.Count > 0;

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private int _librarySortIndex;
    [ObservableProperty] private LibrarySongEntry? _selectedSong;
    [ObservableProperty] private bool _canLaunchSong;

    partial void OnLibrarySortIndexChanged(int value) => RefreshLibrary();

    [RelayCommand]
    private void ClearSearch() => SearchQuery = string.Empty;

    partial void OnSelectedTrackChanged(TrackSummary? value)
    {
        if (IsPreviewPlaying) StopSongPreview();
        UpdateBackingTracks();
    }

    private void UpdateBackingTracks()
    {
        BackingTracks.Clear();
        foreach (var track in _songTrackOptions)
        {
            if (SelectedTrack is { } main && track.Index != main.Index)
                BackingTracks.Add(track);
        }
        OnPropertyChanged(nameof(HasBackingTracks));
    }

    private void SetBackingTrackMuted(int trackIndex, bool muted)
    {
        _previewPlayer.SetBackingTrackMuted(trackIndex, muted);
        _session?.SetBackingTrackMuted(trackIndex, muted);
    }

    [ObservableProperty] private TrackSummary? _selectedTrack;
    [ObservableProperty] private int _selectedDifficultyLevel = 5;
    [ObservableProperty] private bool _useDynamicDifficulty;
    [ObservableProperty] private bool _useWaitMode;
    [ObservableProperty] private bool _autoTuneBeforeSong = true;
    [ObservableProperty] private string _selectedSongPresetSummary = TonePresetLibrary.CleanSparkle.Name;
    [ObservableProperty] private string _selectedSongTuningSummary = "E Standard (E2 A2 D3 G3 B3 E4)";

    private Song? _selectedSongPreview;
    private bool _refreshingLibrary;

    partial void OnSearchQueryChanged(string value) => RefreshLibrary();

    partial void OnSelectedSongChanged(LibrarySongEntry? value)
    {
        // ListBox briefly clears its selection when a search or sort rebuilds the list.
        if (_refreshingLibrary) return;
        LoadSelectedSong(value);
    }

    private void LoadSelectedSong(LibrarySongEntry? value)
    {
        ResetAudioMatch();
        CanLaunchSong = false;
        if (IsPreviewPlaying) StopSongPreview();
        PreviewDurationSec = Math.Max(1, value?.DurationSec ?? 0);
        PreviewTimeText = $"0:00 / {value?.DurationText ?? "0:00"}";
        ToneStudioSongHeader = "Свободная игра";
        SelectedSongTuningSummary = "—";
        SelectedSongPresetSummary = "—";
        _songTrackOptions.Clear();
        SelectedSongTracks.Clear();
        SelectedTrack = null;
        UpdateBackingTracks();
        _selectedSongPreview = null;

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
                _songTrackOptions.Add(new BackingTrackOption(t.Index, t.Name, SetBackingTrackMuted));
            }

            SelectedTrack = SelectedSongTracks.FirstOrDefault(t => !t.IsPercussion && t.IsStringed)
                ?? SelectedSongTracks.FirstOrDefault();

            var song = TabImporter.LoadFromFile(value.SourcePath, SelectedTrack?.Index, generateBackingMidi: false);
            _selectedSongPreview = song;

            var preset = _library.GetPresetForSong(value.Id, song.RecommendedPresetId);
            if (IsFreePlayVisible)
                _songStudioTone = preset;
            else
                ApplyTonePresetToControls(preset);
            SelectedSongPresetSummary = preset.Name;

            string notesStr = string.Join(" ", song.Tuning.OpenStringMidi.Select(m => MusicTheory.MidiToNoteName(m + song.Tuning.Capo)));
            SelectedSongTuningSummary = song.Tuning.Capo > 0
                ? $"{value.TuningLabel} · Капо {song.Tuning.Capo}\n{notesStr}"
                : $"{value.TuningLabel}\n{notesStr}";

            ConfigureGuidedTuner(song.Tuning, song.Title);
            CanLaunchSong = true;
        }
        catch
        {
            // Keep UI responsive if a user file was moved or deleted.
        }
    }

    // --- Tone Studio (Guitar Amp, Pedals, Cabinet IR, FX) ---
    public IReadOnlyList<GuitarTonePreset> FactoryPresets => TonePresetLibrary.All;
    public IReadOnlyList<AmpModel> AvailableAmps { get; } = Enum.GetValues<AmpModel>();
    public IReadOnlyList<CabinetModel> AvailableCabinets { get; } = Enum.GetValues<CabinetModel>();

    [ObservableProperty] private GuitarTonePreset _selectedFactoryPreset = TonePresetLibrary.CleanSparkle;
    [ObservableProperty] private bool _guitarMonitoringEnabled = true;
    [ObservableProperty] private float _guitarMonitorVolume = 0.85f;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(JamButtonText))]
    private bool _isLiveJamRunning;
    public string JamButtonText => IsLiveJamRunning ? "Выключить вход" : "Включить вход";
    [ObservableProperty] private string _toneStudioSongHeader = "Пресет гитары";

    [ObservableProperty] private AmpModel _selectedAmp = AmpModel.CleanTwin;
    [ObservableProperty] private float _ampGain = 0.25f;
    [ObservableProperty] private float _ampBass = 0.50f;
    [ObservableProperty] private float _ampMid = 0.50f;
    [ObservableProperty] private float _ampTreble = 0.55f;
    [ObservableProperty] private float _ampPresence = 0.50f;

    [ObservableProperty] private CabinetModel _selectedCabinet = CabinetModel.Cab1x12Combo;
    [ObservableProperty] private string _customIrPath = string.Empty;

    [ObservableProperty] private float _toneOutputGain = 0.85f;

    public ObservableCollection<PedalSlot> Pedals { get; } = [];
    public IReadOnlyList<PedalOption> PedalCatalog => PedalOption.Catalog;
    [ObservableProperty] private bool _catalogOpen;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SelectionLeft))]
    private int _selectedSlotIndex = 1;
    public double SelectionLeft => 16 + 202 * SelectedSlotIndex;

    public void InstallPedal(PedalOption option, int index)
    {
        if ((uint)index >= Pedals.Count) return;
        Pedals[index] = new PedalSlot(option, PushToneToLiveEngines);
        SelectedSlotIndex = index;
        PushToneToLiveEngines();
    }

    public void SwapPedals(int from, int to)
    {
        if (from == to || (uint)from >= Pedals.Count || (uint)to >= Pedals.Count) return;
        (Pedals[from], Pedals[to]) = (Pedals[to], Pedals[from]);
        SelectedSlotIndex = to;
        PushToneToLiveEngines();
    }

    // --- Song Preview Player Properties ---
    [ObservableProperty] private bool _isPreviewPlaying;
    [ObservableProperty] private bool _isPreviewPaused;
    [ObservableProperty] private bool _previewLoopEnabled = true;
    [ObservableProperty] private bool _isPreviewScrubbing;
    [ObservableProperty] private double _previewPositionSec;
    [ObservableProperty] private double _previewDurationSec = 1.0;
    [ObservableProperty] private string _previewTimeText = "0:00 / 0:00";
    [ObservableProperty] private string _previewButtonText = "Слушать";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StudioLevel))]
    private double _previewVuLevel;
    public double StudioLevel => Math.Max(PreviewVuLevel, TestInputLevel);

    partial void OnPreviewLoopEnabledChanged(bool value) => _previewPlayer.LoopEnabled = value;

    partial void OnPreviewPositionSecChanged(double value)
    {
        PreviewTimeText = $"{FormatMinSec(value)} / {FormatMinSec(PreviewDurationSec)}";
        if (!_updatingPreviewSlider && !IsPreviewScrubbing && _previewPlayer.IsPlaying)
            _previewPlayer.Seek(value);
    }

    partial void OnIsPreviewScrubbingChanged(bool value)
    {
        if (value)
        {
            _resumePreviewAfterScrub = _previewPlayer.IsPlaying && !_previewPlayer.IsPaused;
            if (_resumePreviewAfterScrub) _previewPlayer.TogglePause();
            return;
        }

        if (_previewPlayer.IsPlaying)
        {
            _previewPlayer.Seek(PreviewPositionSec);
            if (_resumePreviewAfterScrub) _previewPlayer.Play();
        }
        _resumePreviewAfterScrub = false;
    }

    partial void OnSelectedFactoryPresetChanged(GuitarTonePreset value)
    {
        if (!_suppressToneSync && value is not null)
        {
            ApplyTonePresetToControls(value);
            PushToneToLiveEngines();
        }
    }

    partial void OnGuitarMonitoringEnabledChanged(bool value) => PushMonitoringToLiveEngines();
    partial void OnGuitarMonitorVolumeChanged(float value) => PushMonitoringToLiveEngines();
    partial void OnSelectedAmpChanged(AmpModel value) => PushToneToLiveEngines();
    partial void OnAmpGainChanged(float value) => PushToneToLiveEngines();
    partial void OnAmpBassChanged(float value) => PushToneToLiveEngines();
    partial void OnAmpMidChanged(float value) => PushToneToLiveEngines();
    partial void OnAmpTrebleChanged(float value) => PushToneToLiveEngines();
    partial void OnAmpPresenceChanged(float value) => PushToneToLiveEngines();
    partial void OnSelectedCabinetChanged(CabinetModel value) => PushToneToLiveEngines();
    partial void OnToneOutputGainChanged(float value) => PushToneToLiveEngines();

    public GuitarTonePreset BuildCurrentTonePreset() => new(
        Id: SelectedFactoryPreset?.Id ?? "custom",
        Name: SelectedFactoryPreset?.Name ?? "Custom Tone",
        Category: SelectedFactoryPreset?.Category ?? "Custom",
        Description: SelectedFactoryPreset?.Description ?? "Пользовательский пресет",
        Amp: SelectedAmp,
        AmpGain: AmpGain,
        Bass: AmpBass,
        Mid: AmpMid,
        Treble: AmpTreble,
        Presence: AmpPresence,
        Cabinet: SelectedCabinet,
        CustomIrPath: string.IsNullOrWhiteSpace(CustomIrPath) ? null : CustomIrPath,
        OutputGain: ToneOutputGain,
        Pedalboard: [.. Pedals.Select(slot => slot.Settings)]);

    private void ApplyTonePresetToControls(GuitarTonePreset p)
    {
        _suppressToneSync = true;
        try
        {
            SelectedFactoryPreset = TonePresetLibrary.FindById(p.Id);
            var pedalboard = p.GetPedalboard();
            for (int i = 0; i < pedalboard.Length; i++)
            {
                var pedal = pedalboard[i];
                var slot = new PedalSlot(PedalOption.Find(pedal.Model), PushToneToLiveEngines, pedal);
                if (i < Pedals.Count)
                    Pedals[i] = slot;
                else
                    Pedals.Add(slot);
            }
            while (Pedals.Count > pedalboard.Length)
                Pedals.RemoveAt(Pedals.Count - 1);
            SelectedAmp = p.Amp;
            AmpGain = p.AmpGain;
            AmpBass = p.Bass;
            AmpMid = p.Mid;
            AmpTreble = p.Treble;
            AmpPresence = p.Presence;
            SelectedCabinet = p.Cabinet;
            CustomIrPath = p.CustomIrPath ?? string.Empty;
            ToneOutputGain = p.OutputGain;
            if (!IsFreePlayVisible) SelectedSongPresetSummary = p.Name;
            ToneStudioSongHeader = SelectedSong?.Title ?? "Свободная игра";
        }
        finally
        {
            _suppressToneSync = false;
        }
    }

    private void PushToneToLiveEngines()
    {
        if (_suppressToneSync)
        {
            return;
        }

        OnManualToneEdit();
        UpdateLiveTone();
    }

    private void UpdateLiveTone()
    {
        var preset = BuildCurrentTonePreset();
        if (!IsFreePlayVisible) SelectedSongPresetSummary = preset.Name;
        _session?.SetTonePreset(preset);
        _liveAmpEngine?.SetPreset(preset);
        _previewPlayer.SetPreset(preset);
    }

    private void PushMonitoringToLiveEngines()
    {
        _session?.SetGuitarMonitoring(GuitarMonitoringEnabled, GuitarMonitorVolume);
        _previewPlayer.SetVolume(GuitarMonitorVolume);
        if (_liveAmpEngine is not null)
        {
            _liveAmpEngine.MonitoringEnabled = GuitarMonitoringEnabled;
            _liveAmpEngine.MonitorVolume = GuitarMonitorVolume;
        }
    }

    // --- Song Preview Commands (Listen to Song through Current AmpliTube Rig!) ---
    [RelayCommand]
    public void ToggleSongPreview()
    {
        if (IsPreviewScrubbing) return;
        if (!IsPreviewPlaying || IsPreviewPaused) MatchSystemAudioCommand.Cancel();

        if (IsPreviewPlaying)
        {
            _previewPlayer.TogglePause();
            IsPreviewPaused = _previewPlayer.IsPaused;
            PreviewButtonText = IsPreviewPaused ? "Продолжить" : "Пауза";
            return;
        }

        StartSongPreview();
    }

    public void StartSongPreview()
    {
        if (SelectedSong is null || !File.Exists(SelectedSong.SourcePath))
        {
            StatusMessage = "Выберите песню в библиотеке для прослушивания.";
            return;
        }

        StopGameplay(showResults: false);
        StopLiveMonitor();

        try
        {
            int? trackIdx = SelectedTrack?.Index;
            var song = TabImporter.LoadFromFile(SelectedSong.SourcePath, trackIdx, omitSelectedFromBacking: true);
            var preset = BuildCurrentTonePreset();

            _previewPlayer.LoopEnabled = PreviewLoopEnabled;
            _previewPlayer.SetVolume(GuitarMonitorVolume);
            _previewPlayer.LoadSong(
                song,
                preset,
                soundFontPath: string.IsNullOrWhiteSpace(SoundFontPath) ? null : SoundFontPath,
                enableBacking: BackingEnabled,
                backingVolume: BackingVolume);
            foreach (var track in BackingTracks)
                _previewPlayer.SetBackingTrackMuted(track.Index, !track.IsAudible);
            _previewPlayer.Play();

            PreviewDurationSec = Math.Max(1.0, _previewPlayer.DurationSec);
            PreviewTimeText = $"0:00 / {FormatMinSec(PreviewDurationSec)}";
            IsPreviewPlaying = true;
            IsPreviewPaused = false;
            PreviewButtonText = "Пауза";
            StatusMessage = $"Прослушивание: «{song.Title}» через стек «{preset.Name}»";

            _previewTimer?.Stop();
            _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _previewTimer.Tick += (_, _) =>
            {
                if (!_previewPlayer.IsPlaying)
                {
                    StopSongPreview();
                    return;
                }

                _updatingPreviewSlider = true;
                try
                {
                    if (!IsPreviewScrubbing)
                        PreviewPositionSec = _previewPlayer.PositionSec;
                    PreviewVuLevel = Math.Clamp(_previewPlayer.OutputLevel * 100.0, 0.0, 100.0);
                }
                finally
                {
                    _updatingPreviewSlider = false;
                }
            };
            _previewTimer.Start();
        }
        catch (Exception ex)
        {
            StopSongPreview();
            StatusMessage = $"Ошибка прослушивания: {ex.Message}";
        }
    }

    [RelayCommand]
    public void StopSongPreview()
    {
        if (IsPreviewPlaying) StatusMessage = "Прослушивание остановлено.";
        _previewTimer?.Stop();
        _previewTimer = null;
        _previewPlayer.Stop();
        IsPreviewScrubbing = false;
        IsPreviewPlaying = false;
        IsPreviewPaused = false;
        PreviewVuLevel = 0.0;
        PreviewButtonText = "Слушать";
        _updatingPreviewSlider = true;
        PreviewPositionSec = 0.0;
        PreviewTimeText = $"0:00 / {FormatMinSec(PreviewDurationSec)}";
        _updatingPreviewSlider = false;
    }

    private static string FormatMinSec(double seconds)
    {
        int total = Math.Max(0, (int)Math.Floor(seconds));
        return $"{total / 60}:{total % 60:D2}";
    }

    [RelayCommand]
    public void SaveToneForSelectedSong()
    {
        if (SelectedSong is null)
        {
            StatusMessage = "Сначала выберите песню в библиотеке.";
            return;
        }

        var preset = BuildCurrentTonePreset();
        _library.SavePresetForSong(SelectedSong.Id, preset, saveCustomParameters: true);
        SelectedSongPresetSummary = preset.Name;
        SaveSettingsInternal();
        StatusMessage = $"Пресет «{preset.Name}» сохранён для песни «{SelectedSong.Title}».";
    }

    [RelayCommand]
    public void AutoMatchToneForSelectedSong()
    {
        if (_selectedSongPreview is null)
        {
            return;
        }

        var recommended = TonePresetLibrary.FindById(_selectedSongPreview.RecommendedPresetId);
        ApplyTonePresetToControls(recommended);
        PushToneToLiveEngines();
        StatusMessage = $"Подобран оригинальный пресет: {recommended.Name}";
    }

    [RelayCommand]
    public void ToggleLiveJamMonitor()
    {
        if (_session is not null && _session.IsRunning)
        {
            StatusMessage = "Живой звук гитары уже идёт в активной игре — крутите ручки, эффект слышен сразу!";
            return;
        }

        if (IsLiveJamRunning)
        {
            StopLiveMonitor();
        }
        else
        {
            StartLiveMonitor(enableGuitarOutput: GuitarMonitoringEnabled, isJam: true);
            if (IsLiveJamRunning) StatusMessage = "Вход гитары активен. Пресеты и педали меняют звук сразу.";
        }
    }

    // --- Play Screen ---
    [ObservableProperty] private string _playingTitle = "—";
    [ObservableProperty] private string _playingArtist = "";
    [ObservableProperty] private string _playingModeLabel = "";
    [ObservableProperty] private int _liveCombo;
    [ObservableProperty] private int _liveMisses;
    [ObservableProperty] private double _liveAccuracy = 100.0;
    [ObservableProperty] private double _playbackSpeed = 1.0;
    [ObservableProperty] private int _highwayRowCount = 1;
    public IReadOnlyList<int> HighwayRowOptions { get; } = [1, 2, 3];
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private bool _isGameScrubbing;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PausedSeekTimeText))]
    private double _pausedSeekSeconds;
    [ObservableProperty] private double _pausedSeekStartSec;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PausedSeekTimeText))]
    private double _pausedSeekEndSec = 1;
    [ObservableProperty] private bool _isInputMuted;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowPlayNavigation))]
    private bool _isSessionActive;
    public bool ShowPlayNavigation => IsSessionActive || IsPlayVisible;
    [ObservableProperty] private bool _metronomeEnabled = true;
    [ObservableProperty] private bool _riffRepeaterEnabled;
    [ObservableProperty] private int _repeaterLoops;
    [ObservableProperty] private Section? _selectedSection;
    public ObservableCollection<Section> CurrentSongSections { get; } = [];

    public string PauseButtonText => IsPaused ? "Продолжить" : "Пауза";
    public string PausedSeekTimeText => $"{FormatMinSec(PausedSeekSeconds)} / {FormatMinSec(PausedSeekEndSec)}";
    public string InputMuteButtonText => IsInputMuted ? "Включить вход" : "Заглушить вход";
    public string LoopButtonText => RiffRepeaterEnabled ? "Снять повтор" : "Повтор";

    private bool _suppressSectionSeek;
    private bool _syncingPausedSeek;

    public Song? CurrentSong { get; private set; }
    public GameSession? ActiveSession => _session;

    public event Action<Song, IReadOnlyList<ChartEvent>>? SongLoadedForHighway;
    public event Action<JudgeEvent>? JudgeEventReceived;
    public event Action<double>? HighwaySeeked;
    public event Action<GameSession>? SessionStarted;
    public event Action? SessionStopped;

    partial void OnPlaybackSpeedChanged(double value) => _session?.SetSpeed(value);
    partial void OnIsPausedChanged(bool value) => OnPropertyChanged(nameof(PauseButtonText));
    partial void OnRiffRepeaterEnabledChanged(bool value) => OnPropertyChanged(nameof(LoopButtonText));

    partial void OnPausedSeekSecondsChanged(double value)
    {
        if (IsPaused && !IsGameScrubbing && !_syncingPausedSeek && _session is { IsRunning: true } session)
            SeekGameTo(session, value);
    }

    partial void OnIsGameScrubbingChanged(bool value)
    {
        if (!value && IsPaused && _session is { IsRunning: true } session)
            SeekGameTo(session, PausedSeekSeconds);
    }

    private void SeekGameTo(GameSession session, double seconds)
    {
        session.SeekToSeconds(seconds);
        HighwaySeeked?.Invoke(session.Clock.Seconds);
    }

    private void SyncPausedSeekPosition(GameSession session)
    {
        _syncingPausedSeek = true;
        try
        {
            PausedSeekSeconds = Math.Clamp(session.Clock.Seconds, PausedSeekStartSec, PausedSeekEndSec);
        }
        finally
        {
            _syncingPausedSeek = false;
        }
    }

    partial void OnSelectedSectionChanged(Section? value)
    {
        if (_suppressSectionSeek || value is null || _session is null || !_session.IsRunning)
        {
            return;
        }

        if (RiffRepeaterEnabled)
        {
            // Restart Riff Repeater loop cleanly on the newly chosen section.
            RestartSong();
            return;
        }

        SeekGameTo(_session, value.StartSec);
        if (IsPaused) SyncPausedSeekPosition(_session);
        StatusMessage = $"Переход к секции: «{value.Name}» ({FormatMinSec(value.StartSec)})";
    }
    partial void OnIsInputMutedChanged(bool value)
    {
        _session?.SetInputMuted(value);
        OnPropertyChanged(nameof(InputMuteButtonText));
    }
    partial void OnMetronomeEnabledChanged(bool value) => _session?.SetMetronomeAudio(value, MetronomeVolume);
    partial void OnMetronomeVolumeChanged(float value) => _session?.SetMetronomeAudio(MetronomeEnabled, value);
    partial void OnBackingEnabledChanged(bool value) => UpdateBackingAudio();
    partial void OnBackingVolumeChanged(float value) => UpdateBackingAudio();

    private void UpdateBackingAudio()
    {
        _session?.SetBackingAudio(BackingEnabled, BackingVolume);
        _previewPlayer.SetBackingAudio(BackingEnabled, BackingVolume);
    }

    // --- Results Screen ---
    [ObservableProperty] private SessionResult? _lastResult;
    [ObservableProperty] private bool _resultIsDemo;
    [ObservableProperty] private string _starsDisplay = "☆☆☆☆☆";
    [ObservableProperty] private string _weakestSectionHint = "";
    public ObservableCollection<MeasureHeatmapItem> MeasureHeatmap { get; } = [];
    public ObservableCollection<SectionStats> ResultSections { get; } = [];

    // --- Guided Song Tuner Screen ---
    [ObservableProperty] private IReadOnlyList<Tuning> _tuningPresets = Tuning.Presets;
    [ObservableProperty] private Tuning _selectedTunerPreset = Tuning.EStandard;
    [ObservableProperty] private int _tunerCapo;
    [ObservableProperty] private string _tunerSongHeader = "Свободная настройка";
    [ObservableProperty] private string _tunerTargetNote = "E2";
    [ObservableProperty] private string _tunerTargetHzText = "82.4 Hz";
    [ObservableProperty] private string _tunerNote = "--";
    [ObservableProperty] private string _tunerHzText = "0.00 Hz";
    [ObservableProperty] private string _tunerCentsText = "0.0 c";
    [ObservableProperty] private string _tunerDirectionArrow = "♪";
    [ObservableProperty] private double _tunerMeterProgress = 50.0; // 0..100 (50 = in tune)
    [ObservableProperty] private double _tunerLockProgress;          // 0..100
    [ObservableProperty] private string _tunerStatusText = "Нажмите «Включить тюнер» и дёрните подсвеченную струну.";
    [ObservableProperty] private bool _isTunerRunning;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ReferenceButtonText))]
    private bool _isReferenceTonePlaying;
    public string ReferenceButtonText => IsReferenceTonePlaying ? "Стоп эталон" : "Эталон струны";
    [ObservableProperty] private bool _allStringsTuned;
    public ObservableCollection<GuidedStringViewItem> GuidedStrings { get; } = [];

    private bool _suppressTunerPresetChange;

    partial void OnSelectedTunerPresetChanged(Tuning value)
    {
        if (!_suppressTunerPresetChange && value is not null)
        {
            ConfigureGuidedTuner(value with { Capo = TunerCapo }, null, updatePresetList: false);
        }
    }

    partial void OnTunerCapoChanged(int value)
    {
        if (!_suppressTunerPresetChange)
        {
            ConfigureGuidedTuner(SelectedTunerPreset with { Capo = Math.Clamp(value, 0, 12) }, null, updatePresetList: false);
        }
    }

    public void ConfigureGuidedTuner(Tuning tuning, string? songTitle, bool updatePresetList = true)
    {
        _suppressTunerPresetChange = true;
        try
        {
            _guidedTuner = new GuidedTunerController(tuning);
            var preset = Tuning.Presets.FirstOrDefault(p => p.OpenStringMidi.SequenceEqual(tuning.OpenStringMidi));
            if (updatePresetList)
            {
                if (preset is null)
                {
                    var customItem = tuning with { Capo = 0 };
                    TuningPresets = [.. Tuning.Presets, customItem];
                    SelectedTunerPreset = customItem;
                }
                else
                {
                    SelectedTunerPreset = preset;
                    if (!ReferenceEquals(TuningPresets, Tuning.Presets))
                    {
                        TuningPresets = Tuning.Presets;
                    }
                }
            }
            TunerCapo = tuning.Capo;
            TunerSongHeader = !string.IsNullOrWhiteSpace(songTitle)
                ? $"{songTitle}  ·  {SelectedTunerPreset.Name}" + (tuning.Capo > 0 ? $" (Капо {tuning.Capo})" : "")
                : $"Строй: {SelectedTunerPreset.Name}" + (tuning.Capo > 0 ? $" (Капо {tuning.Capo})" : "");

            var snap = _guidedTuner.Update(new TunerReading(0, 0, "--", 0, 0, -120, false), 0);
            ApplyGuidedTunerSnapshot(snap);
        }
        finally
        {
            _suppressTunerPresetChange = false;
        }
    }

    private void ApplyGuidedTunerSnapshot(GuidedTunerSnapshot snap)
    {
        TunerTargetNote = snap.TargetNoteName;
        TunerTargetHzText = $"{snap.TargetHz:F2} Гц (Струна {snap.ActiveDisplayStringNumber})";
        TunerNote = snap.HasSignal ? snap.DetectedNoteName : "--";
        TunerHzText = snap.HasSignal ? $"{snap.DetectedHz:F2} Гц" : "Нет сигнала";
        TunerCentsText = snap.HasSignal ? $"{snap.CentsFromTarget:+0.0;-0.0} c" : "—";
        TunerDirectionArrow = snap.DirectionHint;
        TunerMeterProgress = snap.HasSignal ? Math.Clamp(50.0 + snap.CentsFromTarget * 0.5, 0.0, 100.0) : 50.0;
        TunerLockProgress = snap.LockProgress * 100.0;
        TunerStatusText = snap.GuidanceText;
        AllStringsTuned = snap.AllStringsTuned;

        GuidedStrings.Clear();
        foreach (var s in snap.Strings)
        {
            string bg = s.State switch
            {
                StringTuneState.InTune => "#267948",
                StringTuneState.Active => "#12665D",
                StringTuneState.Skipped => "#393D48",
                _ => "#262B35"
            };
            string glyph = s.State switch
            {
                StringTuneState.InTune => "✓",
                StringTuneState.Active => "●",
                StringTuneState.Skipped => "–",
                _ => "○"
            };
            GuidedStrings.Add(new GuidedStringViewItem(
                s.StringIndex,
                s.DisplayStringNumber,
                s.TargetNoteName,
                $"{s.TargetHz:F1} Гц",
                s.State,
                bg,
                glyph));
        }

        if (IsReferenceTonePlaying && _liveAmpEngine is not null)
        {
            _liveAmpEngine.SetReferenceTone((float)_guidedTuner.ActiveTargetHz, 0.22f);
        }
    }

    // --- Calibration Screen ---
    [ObservableProperty] private double _inputLatencyOffsetMs;
    [ObservableProperty] private double _videoLatencyOffsetMs;
    [ObservableProperty] private bool _isFlashActive;
    [ObservableProperty] private string _calibrationStatus = "Подстройте задержку вручную или пройдите тест вспышек.";

    // --- Audio Settings Screen ---
    public IReadOnlyList<AudioBackendType> AvailableBackends { get; } = AudioBackendDefaults.SupportedLiveBackends;
    public IReadOnlyList<int> AvailableSampleRates { get; } = [44100, 48000, 96000];
    public IReadOnlyList<int> AvailableBufferSizes { get; } = [64, 128, 256, 512];
    public IReadOnlyList<DifficultyPreset> AvailableTimingPresets { get; } =
        [DifficultyPreset.Beginner, DifficultyPreset.Normal, DifficultyPreset.Hardcore];
    public IReadOnlyList<string> AvailablePlayerTunings { get; } =
        ["Авто", .. Tuning.Presets.Select(t => t.Name)];

    private List<AudioDeviceInfo> _allAudioDevices = [];
    private bool _filteringDevices;
    public ObservableCollection<AudioDeviceInfo> AudioDevices { get; } = [];
    public string AudioBackendLabel => SelectedAudioBackend switch
    {
        AudioBackendType.WasapiShared => "WASAPI Shared",
        AudioBackendType.WasapiExclusive => "WASAPI Exclusive",
        AudioBackendType.Asio => "ASIO",
        AudioBackendType.PulseAudio => "PulseAudio / PipeWire",
        AudioBackendType.Alsa => "ALSA",
        _ => SelectedAudioBackend.ToString()
    };
    public bool IsAsioBackendSelected => SelectedAudioBackend == AudioBackendType.Asio;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(AudioBackendLabel)), NotifyPropertyChangedFor(nameof(IsAsioBackendSelected))]
    private AudioBackendType _selectedAudioBackend = AudioBackendDefaults.DefaultLiveBackend;

    private static bool IsBackendCompatible(AudioBackendType? deviceBackend, AudioBackendType selectedBackend)
    {
        if (deviceBackend is null)
        {
            return false;
        }

        if (deviceBackend == selectedBackend)
        {
            return true;
        }

        return (deviceBackend is AudioBackendType.WasapiShared or AudioBackendType.WasapiExclusive)
            && (selectedBackend is AudioBackendType.WasapiShared or AudioBackendType.WasapiExclusive);
    }
    [ObservableProperty] private AudioDeviceInfo? _selectedAudioDevice;
    [ObservableProperty] private int _inputChannel;

    partial void OnSelectedAudioBackendChanged(AudioBackendType value)
    {
        if (_allAudioDevices.Count > 0)
        {
            FilterDevicesForBackend();
        }

        RestartAudioInputTestIfActive();
    }

    partial void OnSelectedAudioDeviceChanged(AudioDeviceInfo? value)
    {
        if (!_filteringDevices && value is not null)
        {
            RestartAudioInputTestIfActive();
        }
    }

    partial void OnInputChannelChanged(int value)
    {
        RestartAudioInputTestIfActive();
    }

    partial void OnSampleRateChanged(int value)
    {
        RestartAudioInputTestIfActive();
    }

    partial void OnBufferFramesChanged(int value)
    {
        RestartAudioInputTestIfActive();
    }

    private void RestartAudioInputTestIfActive()
    {
        if (!IsAudioTesting) return;
        StartLiveMonitor(enableGuitarOutput: GuitarMonitoringEnabled);
        IsAudioTesting = IsTunerRunning;
    }
    [ObservableProperty] private int _sampleRate = 48000;
    [ObservableProperty] private int _bufferFrames = 128;
    [ObservableProperty] private DifficultyPreset _selectedTimingPreset = DifficultyPreset.Normal;
    [ObservableProperty] private string _selectedPlayerTuning = "Авто";
    [ObservableProperty] private bool _forgiveOctaves;
    [ObservableProperty] private float _metronomeVolume = 0.45f;
    [ObservableProperty] private bool _backingEnabled = true;
    [ObservableProperty] private float _backingVolume = 0.65f;
    [ObservableProperty] private string _soundFontPath = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StudioLevel))]
    private double _testInputLevel;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AudioTestButtonText))]
    private bool _isAudioTesting;
    public string AudioTestButtonText => IsAudioTesting ? "Остановить тест" : "Тест входа";

    // --- Navigation Commands ---
    [RelayCommand]
    public void Navigate(string screen)
    {
        if (screen == ActiveScreen && (IsExercisesVisible || (IsFreePlayVisible && IsLiveJamRunning) || (IsTunerVisible && IsTunerRunning)))
            return;

        bool enteringFreePlay = screen == "FreePlay" && !IsFreePlayVisible;
        bool leavingFreePlay = IsFreePlayVisible && screen != "FreePlay";
        if (IsExercisesVisible)
        {
            StopExample();
            if (SelectedExercise.IsSprint && ExerciseRunning) ResetExercise();
        }
        // Keep active gameplay music running when visiting Tone Studio or Audio Settings!
        // Stop gameplay cleanly when leaving to Library, Tuner, Calibration, or Results.
        if (screen is not ("Play" or "ToneStudio" or "Settings"))
        {
            StopGameplay(showResults: false);
        }

        if (ExerciseRunning || leavingFreePlay || (IsTunerVisible && screen != "Tuner")
            || screen is not ("Tuner" or "ToneStudio" or "Settings"))
        {
            StopLiveMonitor();
        }

        // Keep song preview running across Library, ToneStudio, and Settings so user can tweak sound live!
        if (screen is not ("Library" or "ToneStudio" or "Settings"))
        {
            StopSongPreview();
        }

        if (ActiveScreen == "Calibration" && screen != "Calibration")
        {
            StopVideoCalibration();
        }

        if (leavingFreePlay)
        {
            _settings.FreePlayTone = BuildCurrentTonePreset();
            SaveSettingsInternal();
        }
        else if (enteringFreePlay)
        {
            _songStudioTone = BuildCurrentTonePreset();
        }

        ActiveScreen = screen;
        if (IsExercisesVisible) StatusMessage = "Настройте гитару в E Standard. Упражнения проверяют звук с гитарного входа.";
        if (enteringFreePlay)
        {
            ApplyTonePresetToControls(_settings.FreePlayTone ?? TonePresetLibrary.CleanSparkle);
        }
        else if (leavingFreePlay && _songStudioTone is { } songTone)
        {
            ApplyTonePresetToControls(songTone);
            PushToneToLiveEngines();
            _songStudioTone = null;
        }

        if (IsFreePlayVisible)
        {
            StartLiveMonitor(enableGuitarOutput: GuitarMonitoringEnabled, isJam: true);
            if (IsLiveJamRunning) StatusMessage = "Вход гитары активен.";
        }
        else if (IsTunerVisible)
        {
            StartLiveMonitor(enableGuitarOutput: GuitarMonitoringEnabled);
            if (IsTunerRunning) StatusMessage = "Вход активен. Сыграйте целевую струну.";
        }
    }

    // --- Library Commands ---
    [RelayCommand]
    public void RefreshLibrary()
    {
        var list = _library.GetAllSongs(SearchQuery);
        var previous = SelectedSong;
        IEnumerable<LibrarySongEntry> sorted = LibrarySortIndex switch
        {
            1 => list.OrderBy(s => s.Artist, StringComparer.CurrentCultureIgnoreCase),
            2 => list.OrderBy(s => s.DurationSec),
            3 => list.OrderByDescending(s => s.HasRecord).ThenByDescending(s => s.BestAccuracy),
            _ => list
        };
        _refreshingLibrary = true;
        try
        {
            Songs.Clear();
            foreach (var s in sorted)
            {
                Songs.Add(s);
            }
            SelectedSong = Songs.FirstOrDefault(s => s.Id == previous?.Id) ?? Songs.FirstOrDefault();
        }
        finally
        {
            _refreshingLibrary = false;
        }
        if (SelectedSong != previous || !CanLaunchSong) LoadSelectedSong(SelectedSong);
    }

    public void ImportTabFile(string filePath)
    {
        if (Directory.Exists(filePath))
        {
            ImportTabFolder(filePath);
            return;
        }

        if (!TabImporter.IsSupportedFile(filePath))
        {
            StatusMessage = $"Неподдерживаемый формат: {Path.GetExtension(filePath)}";
            return;
        }

        try
        {
            var entry = _library.ImportAndRegisterFile(filePath);
            if (string.IsNullOrEmpty(SearchQuery)) RefreshLibrary();
            else ClearSearch();
            SelectedSong = Songs.FirstOrDefault(s => s.Id == entry.Id);
            StatusMessage = $"Импортировано: {entry.Title} (пресет: {SelectedSongPresetSummary})";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Ошибка импорта: {ex.Message}";
        }
    }

    public void RemoveSong(LibrarySongEntry song)
    {
        try
        {
            bool removed = _library.RemoveSong(song.Id);
            RefreshLibrary();
            if (removed) StatusMessage = $"«{song.Title}» удалена из библиотеки.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не удалось удалить песню: {ex.Message}";
        }
    }

    public void ImportTabFolder(string folderPath)
    {
        if (!Directory.Exists(folderPath))
        {
            return;
        }

        int imported = 0;
        int failed = 0;
        foreach (string file in Directory.EnumerateFiles(folderPath, "*.*", SearchOption.AllDirectories))
        {
            if (!TabImporter.IsSupportedFile(file))
            {
                continue;
            }

            try
            {
                _library.ImportAndRegisterFile(file);
                imported++;
            }
            catch
            {
                failed++;
            }
        }

        RefreshLibrary();
        StatusMessage = failed > 0
            ? $"Импортировано из папки: {imported} песен (пропущено с ошибкой: {failed})."
            : $"Импортировано из папки: {imported} песен.";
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
    public void OpenUltimateGuitarSearch()
    {
        string q = !string.IsNullOrWhiteSpace(SearchQuery)
            ? SearchQuery
            : (SelectedSong?.Title ?? string.Empty);
        BrowserHelper.OpenUltimateGuitarSearch(q);
        StatusMessage = "Открыт поиск Guitar Pro табов на Ultimate Guitar.";
    }

    [RelayCommand]
    public void OpenMuseScoreSearch()
    {
        string q = !string.IsNullOrWhiteSpace(SearchQuery)
            ? SearchQuery
            : (SelectedSong?.Title ?? string.Empty);
        BrowserHelper.OpenMuseScoreSearch(q);
        StatusMessage = "Открыт поиск MusicXML на MuseScore.";
    }

    [RelayCommand]
    public void OpenMySongBook()
    {
        BrowserHelper.OpenMySongBook();
        StatusMessage = "Открыт каталог официальных .gp табов mySongBook.";
    }

    [RelayCommand]
    public void OpenSongTuner()
    {
        if (_selectedSongPreview is not null)
        {
            ConfigureGuidedTuner(_selectedSongPreview.Tuning, _selectedSongPreview.Title);
        }

        Navigate("Tuner");
    }

    [RelayCommand]
    public void PlaySelectedWithGuitar()
    {
        bool skipAutoTuneForExplicitTuning = SelectedTimingPreset != DifficultyPreset.Hardcore
            && !string.Equals(SelectedPlayerTuning, "Авто", StringComparison.OrdinalIgnoreCase);

        if (AutoTuneBeforeSong && !skipAutoTuneForExplicitTuning && !AllStringsTuned && _selectedSongPreview is not null)
        {
            ConfigureGuidedTuner(_selectedSongPreview.Tuning, _selectedSongPreview.Title);
            Navigate("Tuner");
            StatusMessage = $"Сначала настройте гитару в строй {_selectedSongPreview.Tuning.Name} (или нажмите «Начать игру»).";
            return;
        }

        StartSong(demoMode: false, repeater: null);
    }

    [RelayCommand]
    public void LaunchGuitarPlayNow() => StartSong(demoMode: false, repeater: null);

    [RelayCommand]
    public void PlaySelectedDemo() => StartSong(demoMode: true, repeater: null);

    public void StartSong(bool demoMode, RiffRepeaterConfig? repeater)
    {
        if (SelectedSong is null || !File.Exists(SelectedSong.SourcePath))
        {
            StatusMessage = "Выберите песню в библиотеке.";
            return;
        }

        StopSongPreview();
        StopLiveMonitor();
        StopGameplay(showResults: false);

        try
        {
            int? trackIdx = SelectedTrack?.Index;
            var song = TabImporter.LoadFromFile(SelectedSong.SourcePath, trackIdx, omitSelectedFromBacking: demoMode);
            CurrentSong = song;

            // Selection already loaded the saved preset. Keep studio edits for this take.
            var tonePreset = CanLaunchSong
                ? BuildCurrentTonePreset()
                : _library.GetPresetForSong(SelectedSong.Id, song.RecommendedPresetId);

            _suppressSectionSeek = true;
            try
            {
                CurrentSongSections.Clear();
                foreach (var sec in song.Sections)
                {
                    CurrentSongSections.Add(sec);
                }

                SelectedSection = repeater is { Enabled: true }
                    ? song.Sections.FirstOrDefault(s => Math.Abs(s.StartSec - repeater.LoopStartSec) < 0.1) ?? song.Sections.FirstOrDefault()
                    : song.Sections.FirstOrDefault();
            }
            finally
            {
                _suppressSectionSeek = false;
            }

            PlayingTitle = song.Title;
            PlayingArtist = $"{song.Artist} • {song.Tuning.Name} • 🎛 {tonePreset.Name}";
            PlayingModeLabel = demoMode ? "ДЕМО (электрогитара)" : $"LIVE ({SelectedAudioBackend})";
            RiffRepeaterEnabled = repeater?.Enabled ?? false;
            PausedSeekStartSec = repeater is { Enabled: true } ? Math.Clamp(repeater.LoopStartSec, 0, song.DurationSec) : 0;
            PausedSeekEndSec = repeater is { Enabled: true } ? Math.Clamp(repeater.LoopEndSec, PausedSeekStartSec, song.DurationSec) : song.DurationSec;
            if (repeater is { Enabled: true }) PlaybackSpeed = repeater.InitialSpeed;
            IsPaused = false;
            LiveCombo = 0;
            LiveMisses = 0;
            LiveAccuracy = 100.0;
            RepeaterLoops = 0;

            SaveSettingsInternal();
            CloseAsioControlPanelHandle();

            IAudioBackend backend;
            if (demoMode)
            {
                backend = FileBackend.CreateDemoOutput(SampleRate);
            }
            else
            {
                backend = AudioBackendFactory.Create(SelectedAudioBackend);
            }

            // The demo has no physical input device latency to compensate.
            var judgeOpt = _settings.ToJudgeOptions() with
            {
                WaitMode = !demoMode && UseWaitMode,
                InputLatencyOffsetMs = demoMode ? 0.0 : _settings.InputLatencyOffsetMs
            };
            if (!demoMode
                && judgeOpt.PlayerTuning is { } explicitTuning
                && !explicitTuning.OpenStringMidi.SequenceEqual(song.Tuning.OpenStringMidi))
            {
                PlayingModeLabel = $"LIVE ({SelectedAudioBackend}) · {explicitTuning.Name}";
            }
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
                RiffRepeater: repeater,
                GuitarMonitoringEnabled: GuitarMonitoringEnabled,
                GuitarMonitorVolume: GuitarMonitorVolume,
                TonePreset: tonePreset,
                SynthesizeGuitar: demoMode);

            if (demoMode)
            {
                // Never start Demo Mode muted from a previous Live session.
                IsInputMuted = false;
            }

            _activeBackend = backend;
            _session = new GameSession(song, sessionCfg, backend);
            _sessionSongId = SelectedSong.Id;
            foreach (var track in BackingTracks)
                _session.SetBackingTrackMuted(track.Index, !track.IsAudible);
            _session.SetInputMuted(IsInputMuted);
            IsSessionActive = true;

            ActiveScreen = "Play";
            SongLoadedForHighway?.Invoke(song, _session.ActiveEvents);

            _session.Start();
            SessionStarted?.Invoke(_session);

            _sessionUiCts = new CancellationTokenSource();
            _ = PumpSessionEventsAsync(_session, _sessionUiCts.Token, _sessionSongId);
            StatusMessage = $"Игра: {song.Title} | Тон: {tonePreset.Name}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не удалось запустить аудиосессию: {ex.Message}";
            StopGameplay(showResults: false);
        }
    }

    private async Task PumpSessionEventsAsync(GameSession session, CancellationToken token, string songId)
    {
        try
        {
            while (!token.IsCancellationRequested && session.IsRunning)
            {
                while (session.Events.TryRead(out var ev))
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!ReferenceEquals(_session, session)) return;
                        LiveCombo = ev.Combo;
                        LiveMisses = session.Judge.FailedCount;
                        LiveAccuracy = session.Judge.AccuracyPercent;
                        RepeaterLoops = session.RepeaterLoopsCompleted;
                        PlaybackSpeed = session.CurrentSpeed;
                        if (!session.IsDemo
                            && session.Judge.DetectedPlayerTuning is { } detTuning
                            && !detTuning.OpenStringMidi.SequenceEqual(session.Song.Tuning.OpenStringMidi))
                        {
                            PlayingModeLabel = $"LIVE ({SelectedAudioBackend}) · {detTuning.Name}";
                        }
                        JudgeEventReceived?.Invoke(ev);
                    });
                }

                await Task.Delay(16, token);
            }

            if (!token.IsCancellationRequested && !session.IsRunning)
            {
                Dispatcher.UIThread.Post(() => FinishAndShowResults(session, songId));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    public void TogglePause()
    {
        if (_session is not { IsRunning: true } session || IsGameScrubbing)
        {
            return;
        }

        bool paused = !IsPaused;
        session.SetPaused(paused);
        if (paused) SyncPausedSeekPosition(session);
        IsPaused = paused;
    }

    [RelayCommand]
    public void ToggleInputMute()
    {
        IsInputMuted = !IsInputMuted;
        StatusMessage = IsInputMuted ? "Микрофон / вход гитары отключён." : "Микрофон / вход гитары включён.";
    }

    [RelayCommand]
    public void RestartSong()
    {
        bool wasDemo = _session?.IsDemo ?? false;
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
        if (_session is { } session && _sessionSongId is { } songId)
        {
            FinishAndShowResults(session, songId);
        }
        else
        {
            StopGameplay(showResults: false);
            ActiveScreen = "Library";
        }
    }

    private void FinishAndShowResults(GameSession session, string songId)
    {
        if (!ReferenceEquals(_session, session)) return;
        var result = StopGameplay(showResults: true);
        if (result is null)
        {
            return;
        }

        if (!session.IsDemo)
        {
            _library.RecordResult(songId, result, "Guitar");
            RefreshLibrary();
        }
        PopulateResultsScreen(result, session.IsDemo);
        ActiveScreen = "Results";
    }

    public SessionResult? StopGameplay(bool showResults)
    {
        _sessionUiCts?.Cancel();
        _sessionUiCts?.Dispose();
        _sessionUiCts = null;
        _sessionSongId = null;

        SessionResult? result = null;
        if (_session is not null)
        {
            result = _session.Stop();
            _session.Dispose();
            _session = null;
        }

        _activeBackend?.Dispose();
        _activeBackend = null;
        IsSessionActive = false;
        IsPaused = false;
        IsGameScrubbing = false;
        SessionStopped?.Invoke();
        return showResults ? result : null;
    }

    public void PopulateResultsScreen(SessionResult result, bool isDemo = false)
    {
        LastResult = result;
        ResultIsDemo = isDemo;
        StarsDisplay = new string('★', Math.Clamp(result.Stars, 0, 5)) + new string('☆', 5 - Math.Clamp(result.Stars, 0, 5));

        MeasureHeatmap.Clear();
        foreach (var m in result.Measures)
        {
            string col = m.AccuracyPercent >= 90 ? "#166554"
                : m.AccuracyPercent >= 70 ? "#895222"
                : "#9C374B";
            MeasureHeatmap.Add(new MeasureHeatmapItem(m.MeasureIndex + 1, $"{m.MeasureIndex + 1}  ·  {m.AccuracyPercent:F0}%", m.AccuracyPercent, col));
        }

        ResultSections.Clear();
        foreach (var s in result.Sections)
        {
            ResultSections.Add(s);
        }

        WeakestSectionHint = result.WeakestSection is not null
            ? $"Попробуйте «{result.WeakestSection.SectionName}» на 75% скорости."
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

        StartSong(ResultIsDemo, rr);
    }

    // --- Guided Tuner & Live Jam Amp Monitor ---
    [RelayCommand]
    public void SelectGuidedString(int stringIndex)
    {
        _guidedTuner.SelectString(stringIndex);
        var snap = _guidedTuner.Update(new TunerReading(0, 0, "--", 0, 0, -120, false), 0);
        ApplyGuidedTunerSnapshot(snap);
    }

    [RelayCommand]
    public void SkipCurrentString()
    {
        _guidedTuner.SkipCurrentString();
        var snap = _guidedTuner.Update(new TunerReading(0, 0, "--", 0, 0, -120, false), 0);
        ApplyGuidedTunerSnapshot(snap);
    }

    [RelayCommand]
    public void ResetGuidedTuner()
    {
        _guidedTuner.Reset();
        var snap = _guidedTuner.Update(new TunerReading(0, 0, "--", 0, 0, -120, false), 0);
        ApplyGuidedTunerSnapshot(snap);
    }

    [RelayCommand]
    public void LoadSelectedSongTuningIntoTuner()
    {
        if (_selectedSongPreview is not null)
        {
            ConfigureGuidedTuner(_selectedSongPreview.Tuning, _selectedSongPreview.Title);
        }
    }

    [RelayCommand]
    public void ToggleReferenceTone()
    {
        if (!IsTunerRunning)
        {
            StartLiveMonitor(enableGuitarOutput: GuitarMonitoringEnabled);
        }

        if (!IsTunerRunning) return;
        IsReferenceTonePlaying = !IsReferenceTonePlaying;
        _liveAmpEngine?.SetReferenceTone(IsReferenceTonePlaying ? (float)_guidedTuner.ActiveTargetHz : 0f, 0.22f);
    }

    private void StartLiveMonitor(bool enableGuitarOutput, bool isJam = false, bool isExercise = false)
    {
        StopLiveMonitor();
        CloseAsioControlPanelHandle();
        try
        {
            SaveSettingsInternal();
            _liveMonitorBackend = _createLiveMonitorBackend(SelectedAudioBackend);
            var inputRing = isJam ? null : new SpscRingBuffer(65536);

            var proc = new LiveMonitorProcessor(inputRing, () => _muteMonitorForCapture,
                isExercise && SelectedExercise.IsSprint ? _chordCues : null);
            _liveMonitorBackend.Start(_settings.ToAudioConfig(), proc);

            int actualSampleRate = _liveMonitorBackend.SampleRate > 0
                ? _liveMonitorBackend.SampleRate
                : (_settings.SampleRate > 0 ? _settings.SampleRate : 48000);
            if (isExercise) _chordCues.SampleRate = actualSampleRate;
            _liveAmpEngine = new GuitarAmpEngine(actualSampleRate)
            {
                MonitoringEnabled = enableGuitarOutput,
                MonitorVolume = GuitarMonitorVolume
            };
            _liveAmpEngine.SetPreset(isExercise ? TonePresetLibrary.CleanSparkle : BuildCurrentTonePreset());
            proc.SetAmp(_liveAmpEngine);

            var tuner = isJam || isExercise ? null : new TunerEngine(actualSampleRate, 4096);
            var detector = isExercise ? new ExerciseDetector(actualSampleRate) : null;
            _tunerCts = new CancellationTokenSource();
            IsTunerRunning = tuner is not null;
            IsLiveJamRunning = isJam;
            ExerciseRunning = isExercise;

            var token = _tunerCts.Token;
            _ = Task.Run(async () =>
            {
                float[] chunk = new float[detector?.HopSize ?? 512];
                var lastTick = DateTime.UtcNow;
                while (!token.IsCancellationRequested)
                {
                    int totalRead = 0;
                    int read;
                    while (inputRing is not null && inputRing.AvailableRead >= chunk.Length && (read = inputRing.Read(chunk)) > 0)
                    {
                        if (detector is not null) CheckExerciseHop(detector, chunk, token);
                        else tuner!.PushSamples(chunk.AsSpan(0, read));
                        totalRead += read;
                    }

                    if (isJam || totalRead > 0)
                    {
                        var r = tuner?.Analyze();
                        float peak = proc.ConsumePeak();
                        var now = DateTime.UtcNow;
                        double dt = Math.Clamp((now - lastTick).TotalSeconds, 0.005, 0.15);
                        lastTick = now;

                        Dispatcher.UIThread.Post(() =>
                        {
                            if (token.IsCancellationRequested) return;
                            TestInputLevel = Math.Clamp(peak * 100.0, 0.0, 100.0);
                            if (r is { } reading)
                                ApplyGuidedTunerSnapshot(_guidedTuner.Update(reading, dt));
                        });
                    }

                    await Task.Delay(25, token);
                }
            }, token);
        }
        catch (Exception ex)
        {
            TunerStatusText = $"Ошибка аудиоустройства: {ex.Message}";
            StatusMessage = $"Ошибка аудиоустройства: {ex.Message}";
            StopLiveMonitor();
        }
    }

    public void StopLiveMonitor()
    {
        if (ExerciseRunning)
        {
            StopSprintClock();
            ExerciseRunning = false;
            ExerciseFeedback = "Пауза. Можно продолжить с этой карточки.";
            ExerciseMistake = false;
        }
        IsTunerRunning = false;
        IsLiveJamRunning = false;
        IsAudioTesting = false;
        TestInputLevel = 0;
        IsReferenceTonePlaying = false;
        _tunerCts?.Cancel();
        _tunerCts?.Dispose();
        _tunerCts = null;
        _liveAmpEngine?.SetReferenceTone(0f);
        _liveMonitorBackend?.Stop();
        _liveMonitorBackend?.Dispose();
        _liveMonitorBackend = null;
        _liveAmpEngine = null;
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
        _allAudioDevices = [.. AudioBackendFactory.ListAllDevices()];
        FilterDevicesForBackend();
    }

    private void FilterDevicesForBackend()
    {
        string? preferredId = SelectedAudioDevice?.Id ?? _settings.AudioDeviceId;

        _filteringDevices = true;
        try
        {
            AudioDevices.Clear();
            foreach (var d in _allAudioDevices)
            {
                if (IsBackendCompatible(d.Backend, SelectedAudioBackend))
                {
                    AudioDevices.Add(d);
                }
            }

            SelectedAudioDevice = AudioDevices.FirstOrDefault(d => d.Id == preferredId)
                ?? AudioDevices.FirstOrDefault(d => d.Id == _settings.AudioDeviceId)
                ?? AudioDevices.FirstOrDefault(d => d.IsDefault)
                ?? AudioDevices.FirstOrDefault();
        }
        finally
        {
            _filteringDevices = false;
        }
    }

    [RelayCommand]
    public void OpenAsioControlPanel()
    {
        try
        {
            if (_liveMonitorBackend is AsioBackend liveAsio && liveAsio.ShowControlPanel())
            {
                StatusMessage = "Открыта панель управления ASIO.";
                return;
            }

            if (_activeBackend is AsioBackend activeAsio && activeAsio.ShowControlPanel())
            {
                StatusMessage = "Открыта панель управления ASIO.";
                return;
            }

            CloseAsioControlPanelHandle();
            _asioPanelHandle = AsioBackend.OpenControlPanel(SelectedAudioDevice?.Id);
            StatusMessage = "Открыта панель управления ASIO.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не удалось открыть панель ASIO: {ex.Message}";
        }
    }

    private void CloseAsioControlPanelHandle()
    {
        if (_asioPanelHandle is not null)
        {
            try { _asioPanelHandle.Dispose(); } catch { }
            _asioPanelHandle = null;
        }
    }

    [RelayCommand]
    public void ToggleAudioInputTest()
    {
        if (IsAudioTesting)
        {
            StopLiveMonitor();
            return;
        }

        StartLiveMonitor(enableGuitarOutput: GuitarMonitoringEnabled);
        IsAudioTesting = IsTunerRunning;
    }

    [RelayCommand]
    public void SaveSettings()
    {
        SaveSettingsInternal();
        StatusMessage = "Настройки сохранены.";
    }

    private void LoadSettingsIntoProperties()
    {
        SelectedAudioBackend = AvailableBackends.Contains(_settings.AudioBackend)
            ? _settings.AudioBackend
            : AudioBackendDefaults.DefaultLiveBackend;
        InputChannel = _settings.InputChannel;
        SampleRate = _settings.SampleRate;
        BufferFrames = _settings.BufferFrames;
        InputLatencyOffsetMs = _settings.InputLatencyOffsetMs;
        VideoLatencyOffsetMs = _settings.VideoLatencyOffsetMs;
        SelectedTimingPreset = _settings.TimingPreset;
        SelectedPlayerTuning = !string.IsNullOrWhiteSpace(_settings.PlayerTuningName)
            && AvailablePlayerTunings.Contains(_settings.PlayerTuningName)
            ? _settings.PlayerTuningName
            : "Авто";
        SelectedDifficultyLevel = _settings.DifficultyLevel;
        UseDynamicDifficulty = _settings.DynamicDifficulty;
        UseWaitMode = _settings.WaitMode;
        ForgiveOctaves = _settings.ForgiveOctaves;
        MetronomeEnabled = _settings.MetronomeEnabled;
        MetronomeVolume = _settings.MetronomeVolume;
        BackingEnabled = _settings.BackingEnabled;
        BackingVolume = _settings.BackingVolume;
        SoundFontPath = _settings.SoundFontPath ?? string.Empty;
        GuitarMonitoringEnabled = _settings.GuitarMonitoringEnabled;
        GuitarMonitorVolume = _settings.GuitarMonitorVolume;
        AutoTuneBeforeSong = _settings.AutoTuneBeforeSong;
    }

    private void SaveSettingsInternal()
    {
        _settings.AudioBackend = SelectedAudioBackend;
        _settings.AudioDeviceId = IsBackendCompatible(SelectedAudioDevice?.Backend, SelectedAudioBackend)
            ? SelectedAudioDevice?.Id
            : null;
        _settings.InputChannel = InputChannel;
        _settings.SampleRate = SampleRate;
        _settings.BufferFrames = BufferFrames;
        _settings.InputLatencyOffsetMs = InputLatencyOffsetMs;
        _settings.VideoLatencyOffsetMs = VideoLatencyOffsetMs;
        _settings.TimingPreset = SelectedTimingPreset;
        _settings.PlayerTuningName = string.Equals(SelectedPlayerTuning, "Авто", StringComparison.OrdinalIgnoreCase)
            ? null
            : SelectedPlayerTuning;
        _settings.DifficultyLevel = SelectedDifficultyLevel;
        _settings.DynamicDifficulty = UseDynamicDifficulty;
        _settings.WaitMode = UseWaitMode;
        _settings.ForgiveOctaves = ForgiveOctaves;
        _settings.MetronomeEnabled = MetronomeEnabled;
        _settings.MetronomeVolume = MetronomeVolume;
        _settings.BackingEnabled = BackingEnabled;
        _settings.BackingVolume = BackingVolume;
        _settings.SoundFontPath = string.IsNullOrWhiteSpace(SoundFontPath) ? null : SoundFontPath;
        _settings.GuitarMonitoringEnabled = GuitarMonitoringEnabled;
        _settings.GuitarMonitorVolume = GuitarMonitorVolume;
        _settings.PlayChordCues = PlayChordCues;
        _settings.AutoTuneBeforeSong = AutoTuneBeforeSong;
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
        StopExample();
        MatchSystemAudioCommand.Cancel();
        if (IsFreePlayVisible)
        {
            _settings.FreePlayTone = BuildCurrentTonePreset();
            SaveSettingsInternal();
        }
        StopSongPreview();
        _previewPlayer.Dispose();
        StopGameplay(showResults: false);
        StopLiveMonitor();
        CloseAsioControlPanelHandle();
        StopVideoCalibration();
    }

    // RT-SAFE processor for live Tuner & Tone Studio monitoring (guitar -> speakers + raw DI -> tuner ring)
    private sealed class LiveMonitorProcessor(SpscRingBuffer? ring, Func<bool> isMuted, ChordCuePlayer? cues) : IAudioProcessor
    {
        private volatile GuitarAmpEngine? _amp;
        private float _peak;

        public void SetAmp(GuitarAmpEngine amp) => _amp = amp;
        public float ConsumePeak() => Interlocked.Exchange(ref _peak, 0f);

        public void Process(ReadOnlySpan<float> input, Span<float> output, long samplePos)
        {
            ring?.Write(input);
            output.Clear();
            var amp = _amp;
            amp?.ProcessAndMixStereo(input, output);
            // Only the raw guitar enters the detector. Cues go straight to the stereo output.
            if (amp is not null) cues?.Mix(output, amp.MonitorVolume);
            // Keep the input meter and effects running, including delay and reverb tails.
            if (isMuted()) output.Clear();

            float peak = 0f;
            for (int i = 0; i < input.Length; i++)
            {
                float a = MathF.Abs(input[i]);
                if (a > peak) peak = a;
            }

            if (peak > Volatile.Read(ref _peak))
            {
                Volatile.Write(ref _peak, peak);
            }
        }
    }
}
