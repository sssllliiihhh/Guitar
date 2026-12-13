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

    private IAudioBackend? _activeBackend;
    private GameSession? _session;
    private CancellationTokenSource? _sessionUiCts;

    // Live tuner / jam rig / audio test resources
    private IAudioBackend? _liveMonitorBackend;
    private SpscRingBuffer? _tunerRing;
    private TunerEngine? _tunerEngine;
    private GuitarAmpEngine? _liveAmpEngine;
    private GuidedTunerController _guidedTuner = new(Tuning.EStandard);
    private CancellationTokenSource? _tunerCts;
    private bool _suppressToneSync;

    // Video calibration state
    private DateTime _lastFlashUtc;
    private readonly List<double> _videoOffsetsMs = [];
    private DispatcherTimer? _flashTimer;

    // Song preview player (listen to any song live through the AmpliTube amp+pedals+cab!)
    private readonly SongPreviewPlayer _previewPlayer = new(48000);
    private DispatcherTimer? _previewTimer;
    private bool _updatingPreviewSlider;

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
            Songs.Add(new LibrarySongEntry("2", "Drop D Power Riff", "FretRun Exercises", "", "alphaTex", "Drop D", 24, 3900, 94.0, 4));
            SelectedSong = Songs[0];
            ApplyTonePresetToControls(TonePresetLibrary.CleanSparkle);
            ConfigureGuidedTuner(Tuning.DropD, "Drop D Power Riff");
            return;
        }

        _settingsService = new SettingsService(customDataDir);
        _settings = _settingsService.Load();

        string? dbPath = customDataDir is not null ? Path.Combine(customDataDir, "fretrun.db") : null;
        _library = new LibraryRepository(dbPath);

        string chartsDir = customChartsDir ?? ResolveChartsDirectory();
        _library.SeedBuiltinCharts(chartsDir);

        LoadSettingsIntoProperties();
        ApplyTonePresetToControls(TonePresetLibrary.CleanSparkle);
        RefreshDevices();
        RefreshLibrary();
        ConfigureGuidedTuner(Tuning.EStandard, null);
    }

    // --- Navigation ---
    [ObservableProperty] private string _activeScreen = "Library";
    public bool IsLibraryVisible => ActiveScreen == "Library";
    public bool IsPlayVisible => ActiveScreen == "Play";
    public bool IsResultsVisible => ActiveScreen == "Results";
    public bool IsToneStudioVisible => ActiveScreen == "ToneStudio";
    public bool IsTunerVisible => ActiveScreen == "Tuner";
    public bool IsCalibrationVisible => ActiveScreen == "Calibration";
    public bool IsSettingsVisible => ActiveScreen == "Settings";

    partial void OnActiveScreenChanged(string value)
    {
        OnPropertyChanged(nameof(IsLibraryVisible));
        OnPropertyChanged(nameof(IsPlayVisible));
        OnPropertyChanged(nameof(IsResultsVisible));
        OnPropertyChanged(nameof(IsToneStudioVisible));
        OnPropertyChanged(nameof(IsTunerVisible));
        OnPropertyChanged(nameof(IsCalibrationVisible));
        OnPropertyChanged(nameof(IsSettingsVisible));
    }

    [ObservableProperty] private string _statusMessage = "Готов к игре. Выберите песню или настройте звук гитары.";

    // --- Library ---
    public ObservableCollection<LibrarySongEntry> Songs { get; } = [];
    public ObservableCollection<TrackSummary> SelectedSongTracks { get; } = [];

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private LibrarySongEntry? _selectedSong;
    [ObservableProperty] private TrackSummary? _selectedTrack;
    [ObservableProperty] private int _selectedDifficultyLevel = 5;
    [ObservableProperty] private bool _useDynamicDifficulty;
    [ObservableProperty] private bool _useWaitMode;
    [ObservableProperty] private bool _autoTuneBeforeSong = true;
    [ObservableProperty] private string _selectedSongPresetSummary = TonePresetLibrary.CleanSparkle.Name;
    [ObservableProperty] private string _selectedSongTuningSummary = "E Standard (E2 A2 D3 G3 B3 E4)";

    private Song? _selectedSongPreview;

    partial void OnSearchQueryChanged(string value) => RefreshLibrary();

    partial void OnSelectedSongChanged(LibrarySongEntry? value)
    {
        SelectedSongTracks.Clear();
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
            }

            SelectedTrack = SelectedSongTracks.FirstOrDefault(t => !t.IsPercussion && t.IsStringed)
                ?? SelectedSongTracks.FirstOrDefault();

            var song = TabImporter.LoadFromFile(value.SourcePath, SelectedTrack?.Index, generateBackingMidi: false);
            _selectedSongPreview = song;

            var preset = _library.GetPresetForSong(value.Id, song.RecommendedPresetId);
            ApplyTonePresetToControls(preset);
            SelectedSongPresetSummary = preset.Name;

            string notesStr = string.Join(" ", song.Tuning.OpenStringMidi.Select(m => MusicTheory.MidiToNoteName(m + song.Tuning.Capo)));
            SelectedSongTuningSummary = song.Tuning.Capo > 0
                ? $"{song.Tuning.Name} + Капо {song.Tuning.Capo} ({notesStr})"
                : $"{song.Tuning.Name} ({notesStr})";

            ConfigureGuidedTuner(song.Tuning, song.Title);
        }
        catch
        {
            // Keep UI responsive if a user file was moved or deleted.
        }
    }

    // --- Tone Studio (Guitar Amp, Pedals, Cabinet IR, FX) ---
    public IReadOnlyList<GuitarTonePreset> FactoryPresets => TonePresetLibrary.All;
    public IReadOnlyList<PedalType> AvailablePedals { get; } = Enum.GetValues<PedalType>();
    public IReadOnlyList<AmpModel> AvailableAmps { get; } = Enum.GetValues<AmpModel>();
    public IReadOnlyList<CabinetModel> AvailableCabinets { get; } = Enum.GetValues<CabinetModel>();
    public IReadOnlyList<ModulationType> AvailableModulations { get; } = Enum.GetValues<ModulationType>();

    [ObservableProperty] private GuitarTonePreset _selectedFactoryPreset = TonePresetLibrary.CleanSparkle;
    [ObservableProperty] private bool _guitarMonitoringEnabled = true;
    [ObservableProperty] private float _guitarMonitorVolume = 0.85f;
    [ObservableProperty] private bool _isLiveJamRunning;
    [ObservableProperty] private string _toneStudioSongHeader = "Пресет гитары";

    [ObservableProperty] private bool _gateEnabled = true;
    [ObservableProperty] private float _gateThresholdDb = -52f;
    [ObservableProperty] private bool _compEnabled;
    [ObservableProperty] private float _compAmount = 0.35f;

    [ObservableProperty] private PedalType _selectedPedal = PedalType.None;
    [ObservableProperty] private float _pedalDrive = 0.45f;
    [ObservableProperty] private float _pedalTone = 0.55f;
    [ObservableProperty] private float _pedalLevel = 0.75f;

    [ObservableProperty] private AmpModel _selectedAmp = AmpModel.CleanTwin;
    [ObservableProperty] private float _ampGain = 0.25f;
    [ObservableProperty] private float _ampBass = 0.50f;
    [ObservableProperty] private float _ampMid = 0.50f;
    [ObservableProperty] private float _ampTreble = 0.55f;
    [ObservableProperty] private float _ampPresence = 0.50f;

    [ObservableProperty] private CabinetModel _selectedCabinet = CabinetModel.Cab1x12Combo;
    [ObservableProperty] private string _customIrPath = string.Empty;

    [ObservableProperty] private ModulationType _selectedModulation = ModulationType.None;
    [ObservableProperty] private float _modRateHz = 1.1f;
    [ObservableProperty] private float _modDepth = 0.35f;
    [ObservableProperty] private float _modMix = 0.25f;

    [ObservableProperty] private bool _delayEnabled;
    [ObservableProperty] private float _delayTimeMs = 320f;
    [ObservableProperty] private float _delayFeedback = 0.28f;
    [ObservableProperty] private float _delayMix = 0.18f;

    [ObservableProperty] private bool _reverbEnabled = true;
    [ObservableProperty] private float _reverbRoomSize = 0.45f;
    [ObservableProperty] private float _reverbMix = 0.20f;
    [ObservableProperty] private float _toneOutputGain = 0.85f;

    // --- AmpliTube Visual Styling Helpers (LEDs & Gear Chassis Colors) ---
    public string GateLedHex => GateEnabled ? "#EF4444" : "#334155";
    public string CompLedHex => CompEnabled ? "#38BDF8" : "#334155";
    public string DriveLedHex => SelectedPedal != PedalType.None ? "#22C55E" : "#334155";
    public string ModLedHex => SelectedModulation != ModulationType.None ? "#C084FC" : "#334155";
    public string DelayLedHex => DelayEnabled ? "#F59E0B" : "#334155";
    public string ReverbLedHex => ReverbEnabled ? "#2DD4BF" : "#334155";

    public string DrivePedalBgHex => SelectedPedal switch
    {
        PedalType.TubeScreamer => "#14532D",
        PedalType.RatDistortion => "#18181B",
        PedalType.BigMuffFuzz => "#450A0A",
        PedalType.CleanBoost => "#78350F",
        _ => "#1E293B"
    };

    public string DrivePedalAccentHex => SelectedPedal switch
    {
        PedalType.TubeScreamer => "#4ADE80",
        PedalType.RatDistortion => "#F87171",
        PedalType.BigMuffFuzz => "#FB7185",
        PedalType.CleanBoost => "#FBBF24",
        _ => "#64748B"
    };

    public string DrivePedalTitle => SelectedPedal switch
    {
        PedalType.TubeScreamer => "OVERDRIVE TS-808",
        PedalType.RatDistortion => "DISTORTION PRO-RAT",
        PedalType.BigMuffFuzz => "BIG FUZZ SUSTAIN",
        PedalType.CleanBoost => "CLEAN BOOST",
        _ => "BYPASS"
    };

    public string AmpFaceplateBgHex => SelectedAmp switch
    {
        AmpModel.BritishCrunch => "#422006",
        AmpModel.ModernHighGain => "#1C1917",
        AmpModel.BluesTweed => "#713F12",
        AmpModel.AcousticPreamp => "#2E1F14",
        _ => "#1E293B"
    };

    public string AmpFaceplateAccentHex => SelectedAmp switch
    {
        AmpModel.BritishCrunch => "#FBBF24",
        AmpModel.ModernHighGain => "#EF4444",
        AmpModel.BluesTweed => "#FDE047",
        AmpModel.AcousticPreamp => "#34D399",
        _ => "#38BDF8"
    };

    public string AmpHeadTitle => SelectedAmp switch
    {
        AmpModel.CleanTwin => "AMERICAN TWIN CLEAN 100W",
        AmpModel.AcousticPreamp => "STUDIO ACOUSTIC PREAMP",
        AmpModel.BluesTweed => "VINTAGE TWEED DELUXE 40W",
        AmpModel.BritishCrunch => "BRITISH PLEXI JCM 100W",
        AmpModel.ModernHighGain => "RECTIFIER HIGH-GAIN 120W",
        _ => "GUITAR AMP"
    };

    // --- Song Preview Player Properties ---
    [ObservableProperty] private bool _isPreviewPlaying;
    [ObservableProperty] private bool _isPreviewPaused;
    [ObservableProperty] private bool _previewLoopEnabled = true;
    [ObservableProperty] private double _previewPositionSec;
    [ObservableProperty] private double _previewDurationSec = 1.0;
    [ObservableProperty] private string _previewTimeText = "0:00 / 0:00";
    [ObservableProperty] private string _previewButtonText = "🎧 Прослушать песню";
    [ObservableProperty] private double _previewVuLevel;

    partial void OnPreviewLoopEnabledChanged(bool value) => _previewPlayer.LoopEnabled = value;

    partial void OnPreviewPositionSecChanged(double value)
    {
        if (!_updatingPreviewSlider && _previewPlayer.IsPlaying)
        {
            _previewPlayer.Seek(value);
        }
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
    partial void OnGateEnabledChanged(bool value) => PushToneToLiveEngines();
    partial void OnGateThresholdDbChanged(float value) => PushToneToLiveEngines();
    partial void OnCompEnabledChanged(bool value) => PushToneToLiveEngines();
    partial void OnCompAmountChanged(float value) => PushToneToLiveEngines();
    partial void OnSelectedPedalChanged(PedalType value) => PushToneToLiveEngines();
    partial void OnPedalDriveChanged(float value) => PushToneToLiveEngines();
    partial void OnPedalToneChanged(float value) => PushToneToLiveEngines();
    partial void OnPedalLevelChanged(float value) => PushToneToLiveEngines();
    partial void OnSelectedAmpChanged(AmpModel value) => PushToneToLiveEngines();
    partial void OnAmpGainChanged(float value) => PushToneToLiveEngines();
    partial void OnAmpBassChanged(float value) => PushToneToLiveEngines();
    partial void OnAmpMidChanged(float value) => PushToneToLiveEngines();
    partial void OnAmpTrebleChanged(float value) => PushToneToLiveEngines();
    partial void OnAmpPresenceChanged(float value) => PushToneToLiveEngines();
    partial void OnSelectedCabinetChanged(CabinetModel value) => PushToneToLiveEngines();
    partial void OnSelectedModulationChanged(ModulationType value) => PushToneToLiveEngines();
    partial void OnModRateHzChanged(float value) => PushToneToLiveEngines();
    partial void OnModDepthChanged(float value) => PushToneToLiveEngines();
    partial void OnModMixChanged(float value) => PushToneToLiveEngines();
    partial void OnDelayEnabledChanged(bool value) => PushToneToLiveEngines();
    partial void OnDelayTimeMsChanged(float value) => PushToneToLiveEngines();
    partial void OnDelayFeedbackChanged(float value) => PushToneToLiveEngines();
    partial void OnDelayMixChanged(float value) => PushToneToLiveEngines();
    partial void OnReverbEnabledChanged(bool value) => PushToneToLiveEngines();
    partial void OnReverbRoomSizeChanged(float value) => PushToneToLiveEngines();
    partial void OnReverbMixChanged(float value) => PushToneToLiveEngines();
    partial void OnToneOutputGainChanged(float value) => PushToneToLiveEngines();

    public GuitarTonePreset BuildCurrentTonePreset() => new(
        Id: SelectedFactoryPreset?.Id ?? "custom",
        Name: SelectedFactoryPreset?.Name ?? "Custom Tone",
        Category: SelectedFactoryPreset?.Category ?? "Custom",
        Description: SelectedFactoryPreset?.Description ?? "Пользовательский пресет",
        GateEnabled: GateEnabled,
        GateThresholdDb: GateThresholdDb,
        CompEnabled: CompEnabled,
        CompAmount: CompAmount,
        Pedal: SelectedPedal,
        PedalDrive: PedalDrive,
        PedalTone: PedalTone,
        PedalLevel: PedalLevel,
        Amp: SelectedAmp,
        AmpGain: AmpGain,
        Bass: AmpBass,
        Mid: AmpMid,
        Treble: AmpTreble,
        Presence: AmpPresence,
        Cabinet: SelectedCabinet,
        CustomIrPath: string.IsNullOrWhiteSpace(CustomIrPath) ? null : CustomIrPath,
        Modulation: SelectedModulation,
        ModRateHz: ModRateHz,
        ModDepth: ModDepth,
        ModMix: ModMix,
        DelayEnabled: DelayEnabled,
        DelayTimeMs: DelayTimeMs,
        DelayFeedback: DelayFeedback,
        DelayMix: DelayMix,
        ReverbEnabled: ReverbEnabled,
        ReverbRoomSize: ReverbRoomSize,
        ReverbMix: ReverbMix,
        OutputGain: ToneOutputGain);

    private void ApplyTonePresetToControls(GuitarTonePreset p)
    {
        _suppressToneSync = true;
        try
        {
            SelectedFactoryPreset = TonePresetLibrary.FindById(p.Id);
            GateEnabled = p.GateEnabled;
            GateThresholdDb = p.GateThresholdDb;
            CompEnabled = p.CompEnabled;
            CompAmount = p.CompAmount;
            SelectedPedal = p.Pedal;
            PedalDrive = p.PedalDrive;
            PedalTone = p.PedalTone;
            PedalLevel = p.PedalLevel;
            SelectedAmp = p.Amp;
            AmpGain = p.AmpGain;
            AmpBass = p.Bass;
            AmpMid = p.Mid;
            AmpTreble = p.Treble;
            AmpPresence = p.Presence;
            SelectedCabinet = p.Cabinet;
            CustomIrPath = p.CustomIrPath ?? string.Empty;
            SelectedModulation = p.Modulation;
            ModRateHz = p.ModRateHz;
            ModDepth = p.ModDepth;
            ModMix = p.ModMix;
            DelayEnabled = p.DelayEnabled;
            DelayTimeMs = p.DelayTimeMs;
            DelayFeedback = p.DelayFeedback;
            DelayMix = p.DelayMix;
            ReverbEnabled = p.ReverbEnabled;
            ReverbRoomSize = p.ReverbRoomSize;
            ReverbMix = p.ReverbMix;
            ToneOutputGain = p.OutputGain;
            SelectedSongPresetSummary = p.Name;
            ToneStudioSongHeader = SelectedSong is not null
                ? $"Пресет для песни: «{SelectedSong.Title}»"
                : "Тон-студия (гитарный стек)";
            NotifyAmpliTubeVisualsChanged();
        }
        finally
        {
            _suppressToneSync = false;
        }
    }

    private void NotifyAmpliTubeVisualsChanged()
    {
        OnPropertyChanged(nameof(GateLedHex));
        OnPropertyChanged(nameof(CompLedHex));
        OnPropertyChanged(nameof(DriveLedHex));
        OnPropertyChanged(nameof(ModLedHex));
        OnPropertyChanged(nameof(DelayLedHex));
        OnPropertyChanged(nameof(ReverbLedHex));
        OnPropertyChanged(nameof(DrivePedalBgHex));
        OnPropertyChanged(nameof(DrivePedalAccentHex));
        OnPropertyChanged(nameof(DrivePedalTitle));
        OnPropertyChanged(nameof(AmpFaceplateBgHex));
        OnPropertyChanged(nameof(AmpFaceplateAccentHex));
        OnPropertyChanged(nameof(AmpHeadTitle));
    }

    private void PushToneToLiveEngines()
    {
        if (_suppressToneSync)
        {
            return;
        }

        NotifyAmpliTubeVisualsChanged();
        var preset = BuildCurrentTonePreset();
        SelectedSongPresetSummary = preset.Name;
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

    [RelayCommand] public void ToggleGate() => GateEnabled = !GateEnabled;
    [RelayCommand] public void ToggleComp() => CompEnabled = !CompEnabled;
    [RelayCommand] public void ToggleDelay() => DelayEnabled = !DelayEnabled;
    [RelayCommand] public void ToggleReverb() => ReverbEnabled = !ReverbEnabled;

    [RelayCommand]
    public void ToggleDrivePedal()
    {
        SelectedPedal = SelectedPedal == PedalType.None ? PedalType.TubeScreamer : PedalType.None;
    }

    [RelayCommand]
    public void ToggleModulation()
    {
        SelectedModulation = SelectedModulation == ModulationType.None ? ModulationType.Chorus : ModulationType.None;
    }

    // --- Song Preview Commands (Listen to Song through Current AmpliTube Rig!) ---
    [RelayCommand]
    public void ToggleSongPreview()
    {
        if (IsPreviewPlaying)
        {
            _previewPlayer.TogglePause();
            IsPreviewPaused = _previewPlayer.IsPaused;
            PreviewButtonText = IsPreviewPaused ? "▶ Продолжить" : "⏸ Пауза";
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
            var song = TabImporter.LoadFromFile(SelectedSong.SourcePath, trackIdx, generateBackingMidi: true);
            var preset = BuildCurrentTonePreset();

            _previewPlayer.LoopEnabled = PreviewLoopEnabled;
            _previewPlayer.SetVolume(GuitarMonitorVolume);
            _previewPlayer.LoadSong(
                song,
                preset,
                soundFontPath: string.IsNullOrWhiteSpace(SoundFontPath) ? null : SoundFontPath,
                enableBacking: BackingEnabled,
                backingVolume: BackingVolume);
            _previewPlayer.Play();

            PreviewDurationSec = Math.Max(1.0, _previewPlayer.DurationSec);
            IsPreviewPlaying = true;
            IsPreviewPaused = false;
            PreviewButtonText = "⏸ Пауза";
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
                    PreviewPositionSec = _previewPlayer.PositionSec;
                    PreviewVuLevel = Math.Clamp(_previewPlayer.OutputLevel * 100.0, 0.0, 100.0);
                    PreviewTimeText = $"{FormatMinSec(_previewPlayer.PositionSec)} / {FormatMinSec(_previewPlayer.DurationSec)}";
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
            StatusMessage = $"Ошибка прослушивания: {ex.Message}";
            StopSongPreview();
        }
    }

    [RelayCommand]
    public void StopSongPreview()
    {
        _previewTimer?.Stop();
        _previewTimer = null;
        _previewPlayer.Stop();
        IsPreviewPlaying = false;
        IsPreviewPaused = false;
        PreviewVuLevel = 0.0;
        PreviewButtonText = "🎧 Прослушать песню";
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
            StartLiveMonitor(enableGuitarOutput: true);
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
    [ObservableProperty] private bool _isInputMuted;
    [ObservableProperty] private bool _isSessionActive;
    [ObservableProperty] private bool _metronomeEnabled = true;
    [ObservableProperty] private bool _riffRepeaterEnabled;
    [ObservableProperty] private int _repeaterLoops;
    [ObservableProperty] private Section? _selectedSection;
    public ObservableCollection<Section> CurrentSongSections { get; } = [];

    public string PauseButtonText => IsPaused ? "▶ Продолжить (Space)" : "⏸ Пауза (Space)";
    public string InputMuteButtonText => IsInputMuted ? "🔇 Микрофон: ВЫКЛ" : "🎤 Микрофон: ВКЛ";
    public string LoopButtonText => RiffRepeaterEnabled ? "🔁 Луп: ВКЛ" : "🔁 Луп";

    private bool _suppressSectionSeek;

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

        _session.SeekToSeconds(value.StartSec);
        HighwaySeeked?.Invoke(value.StartSec);
        StatusMessage = $"Переход к секции: «{value.Name}» ({FormatMinSec(value.StartSec)})";
    }
    partial void OnIsInputMutedChanged(bool value)
    {
        _session?.SetInputMuted(value);
        OnPropertyChanged(nameof(InputMuteButtonText));
    }
    partial void OnMetronomeEnabledChanged(bool value) => _session?.SetMetronomeAudio(value, MetronomeVolume);
    partial void OnMetronomeVolumeChanged(float value) => _session?.SetMetronomeAudio(MetronomeEnabled, value);
    partial void OnBackingEnabledChanged(bool value) => _session?.SetBackingAudio(value, BackingVolume);
    partial void OnBackingVolumeChanged(float value) => _session?.SetBackingAudio(BackingEnabled, value);

    // --- Results Screen ---
    [ObservableProperty] private SessionResult? _lastResult;
    [ObservableProperty] private string _starsDisplay = "☆☆☆☆☆";
    [ObservableProperty] private string _weakestSectionHint = "";
    public ObservableCollection<MeasureHeatmapItem> MeasureHeatmap { get; } = [];
    public ObservableCollection<SectionStats> ResultSections { get; } = [];

    // --- Guided Song Tuner Screen ---
    public IReadOnlyList<Tuning> TuningPresets => Tuning.Presets;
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
    [ObservableProperty] private bool _isReferenceTonePlaying;
    [ObservableProperty] private bool _allStringsTuned;
    public ObservableCollection<GuidedStringViewItem> GuidedStrings { get; } = [];

    private bool _suppressTunerPresetChange;

    partial void OnSelectedTunerPresetChanged(Tuning value)
    {
        if (!_suppressTunerPresetChange && value is not null)
        {
            ConfigureGuidedTuner(value with { Capo = TunerCapo }, null);
        }
    }

    partial void OnTunerCapoChanged(int value)
    {
        if (!_suppressTunerPresetChange)
        {
            ConfigureGuidedTuner(SelectedTunerPreset with { Capo = Math.Clamp(value, 0, 12) }, null);
        }
    }

    public void ConfigureGuidedTuner(Tuning tuning, string? songTitle)
    {
        _suppressTunerPresetChange = true;
        try
        {
            _guidedTuner = new GuidedTunerController(tuning);
            TunerCapo = tuning.Capo;
            TunerSongHeader = !string.IsNullOrWhiteSpace(songTitle)
                ? $"Настройка под песню «{songTitle}» — строй {tuning.Name}" + (tuning.Capo > 0 ? $" (Капо {tuning.Capo})" : "")
                : $"Строй: {tuning.Name}" + (tuning.Capo > 0 ? $" (Капо {tuning.Capo})" : "");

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
                StringTuneState.InTune => "#15803D",
                StringTuneState.Active => "#0284C7",
                StringTuneState.Skipped => "#475569",
                _ => "#1E293B"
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
        // Keep active gameplay music running when visiting Tone Studio or Audio Settings!
        // Stop gameplay cleanly when leaving to Library, Tuner, Calibration, or Results.
        if (screen is not ("Play" or "ToneStudio" or "Settings"))
        {
            StopGameplay(showResults: false);
        }

        if (screen is not ("Tuner" or "ToneStudio" or "Settings"))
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
            RefreshLibrary();
            SelectedSong = Songs.FirstOrDefault(s => s.Id == entry.Id);
            StatusMessage = $"Импортировано: {entry.Title} (пресет: {SelectedSongPresetSummary})";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Ошибка импорта: {ex.Message}";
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

        ActiveScreen = "Tuner";
    }

    [RelayCommand]
    public void PlaySelectedWithGuitar()
    {
        if (AutoTuneBeforeSong && !AllStringsTuned && _selectedSongPreview is not null)
        {
            ConfigureGuidedTuner(_selectedSongPreview.Tuning, _selectedSongPreview.Title);
            ActiveScreen = "Tuner";
            StatusMessage = $"Сначала настройте гитару в строй {_selectedSongPreview.Tuning.Name} (или нажмите «Начать игру!»).";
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
            var song = TabImporter.LoadFromFile(SelectedSong.SourcePath, trackIdx, generateBackingMidi: true);
            CurrentSong = song;

            // Load per-song preset (saved in SQLite or auto-matched to the song's instrument/tuning).
            var tonePreset = _library.GetPresetForSong(SelectedSong.Id, song.RecommendedPresetId);
            ApplyTonePresetToControls(tonePreset);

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
                var demoEvents = DifficultyGenerator.GenerateLevel(song, SelectedDifficultyLevel);
                float[] demoBuf = DemoGuitarSynth.RenderDemoPerformance(song, SampleRate, PlaybackSpeed, demoEvents);
                // Enable real speaker playback in Demo Mode so the user hears the amp + pedals + cab IR!
                backend = new FileBackend(demoBuf, SampleRate, realTimePacing: true, enableSpeakerOutput: true);
            }
            else
            {
                backend = AudioBackendFactory.Create(SelectedAudioBackend);
            }

            // Demo Mode uses a virtual zero-latency audio file, so do not apply real-interface hardware latency compensation.
            var judgeOpt = _settings.ToJudgeOptions() with
            {
                WaitMode = UseWaitMode,
                InputLatencyOffsetMs = demoMode ? 0.0 : _settings.InputLatencyOffsetMs
            };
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
                TonePreset: tonePreset);

            if (demoMode)
            {
                // Never start Demo Mode muted from a previous Live session.
                IsInputMuted = false;
            }

            _activeBackend = backend;
            _session = new GameSession(song, sessionCfg, backend);
            _session.SetInputMuted(IsInputMuted);
            IsSessionActive = true;

            ActiveScreen = "Play";
            SongLoadedForHighway?.Invoke(song, _session.ActiveEvents);

            _session.Start();
            SessionStarted?.Invoke(_session);

            _sessionUiCts = new CancellationTokenSource();
            _ = PumpSessionEventsAsync(_session, _sessionUiCts.Token, SelectedSong.Id, demoMode ? "Demo" : "Guitar");
            StatusMessage = $"Игра: {song.Title} | Тон: {tonePreset.Name}";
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
    public void ToggleInputMute()
    {
        IsInputMuted = !IsInputMuted;
        StatusMessage = IsInputMuted ? "Микрофон / вход гитары отключён." : "Микрофон / вход гитары включён.";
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
        IsSessionActive = false;
        IsPaused = false;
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

    // --- Guided Tuner & Live Jam Amp Monitor ---
    [RelayCommand]
    public void ToggleTuner()
    {
        if (IsTunerRunning)
        {
            StopLiveMonitor();
        }
        else
        {
            StartLiveMonitor(enableGuitarOutput: GuitarMonitoringEnabled);
        }
    }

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

        IsReferenceTonePlaying = !IsReferenceTonePlaying;
        _liveAmpEngine?.SetReferenceTone(IsReferenceTonePlaying ? (float)_guidedTuner.ActiveTargetHz : 0f, 0.22f);
    }

    private void StartLiveMonitor(bool enableGuitarOutput)
    {
        StopLiveMonitor();
        try
        {
            SaveSettingsInternal();
            _liveMonitorBackend = AudioBackendFactory.Create(SelectedAudioBackend);
            _tunerRing = new SpscRingBuffer(65536);

            int sr = _settings.SampleRate > 0 ? _settings.SampleRate : 48000;
            _liveAmpEngine = new GuitarAmpEngine(sr)
            {
                MonitoringEnabled = enableGuitarOutput,
                MonitorVolume = GuitarMonitorVolume
            };
            _liveAmpEngine.SetPreset(BuildCurrentTonePreset());

            var proc = new LiveMonitorProcessor(_tunerRing, _liveAmpEngine, lvl =>
            {
                TestInputLevel = Math.Clamp(lvl * 100.0, 0.0, 100.0);
            });

            _liveMonitorBackend.Start(_settings.ToAudioConfig(), proc);
            _tunerEngine = new TunerEngine(_liveMonitorBackend.SampleRate, 4096);
            _tunerCts = new CancellationTokenSource();
            IsTunerRunning = true;
            IsLiveJamRunning = enableGuitarOutput;

            var token = _tunerCts.Token;
            _ = Task.Run(async () =>
            {
                float[] chunk = new float[512];
                var lastTick = DateTime.UtcNow;
                while (!token.IsCancellationRequested && _tunerRing is not null && _tunerEngine is not null)
                {
                    int read = _tunerRing.Read(chunk);
                    if (read > 0)
                    {
                        _tunerEngine.PushSamples(chunk.AsSpan(0, read));
                        var r = _tunerEngine.Analyze();
                        var now = DateTime.UtcNow;
                        double dt = Math.Clamp((now - lastTick).TotalSeconds, 0.005, 0.15);
                        lastTick = now;

                        Dispatcher.UIThread.Post(() =>
                        {
                            var snap = _guidedTuner.Update(r, dt);
                            ApplyGuidedTunerSnapshot(snap);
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
        IsTunerRunning = false;
        IsLiveJamRunning = false;
        IsAudioTesting = false;
        IsReferenceTonePlaying = false;
        _tunerCts?.Cancel();
        _tunerCts?.Dispose();
        _tunerCts = null;
        _liveAmpEngine?.SetReferenceTone(0f);
        _liveMonitorBackend?.Stop();
        _liveMonitorBackend?.Dispose();
        _liveMonitorBackend = null;
        _tunerRing = null;
        _tunerEngine = null;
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
            StopLiveMonitor();
            return;
        }

        IsAudioTesting = true;
        StartLiveMonitor(enableGuitarOutput: GuitarMonitoringEnabled);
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
        GuitarMonitoringEnabled = _settings.GuitarMonitoringEnabled;
        GuitarMonitorVolume = _settings.GuitarMonitorVolume;
        AutoTuneBeforeSong = _settings.AutoTuneBeforeSong;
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
        _settings.GuitarMonitoringEnabled = GuitarMonitoringEnabled;
        _settings.GuitarMonitorVolume = GuitarMonitorVolume;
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
        StopSongPreview();
        _previewPlayer.Dispose();
        StopGameplay(showResults: false);
        StopLiveMonitor();
        StopVideoCalibration();
    }

    // RT-SAFE processor for live Tuner & Tone Studio monitoring (guitar -> speakers + raw DI -> tuner ring)
    private sealed class LiveMonitorProcessor(SpscRingBuffer ring, GuitarAmpEngine amp, Action<float> onPeak) : IAudioProcessor
    {
        public void Process(ReadOnlySpan<float> input, Span<float> output, long samplePos)
        {
            ring.Write(input);
            output.Clear();
            amp.ProcessAndMixStereo(input, output);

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
