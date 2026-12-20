// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using FretRun.Core;

namespace FretRun.App.Services;

public sealed class AppSettings
{
    public AudioBackendType AudioBackend { get; set; } = AudioBackendDefaults.DefaultLiveBackend;
    public string? AudioDeviceId { get; set; }
    public int InputChannel { get; set; }
    public int SampleRate { get; set; } = 48000;
    public int BufferFrames { get; set; } = 128;

    public double InputLatencyOffsetMs { get; set; }
    public double VideoLatencyOffsetMs { get; set; }

    public DifficultyPreset TimingPreset { get; set; } = DifficultyPreset.Normal;
    public int DifficultyLevel { get; set; } = 5;
    public bool DynamicDifficulty { get; set; }
    public bool WaitMode { get; set; }
    public bool ForgiveOctaves { get; set; }

    public bool MetronomeEnabled { get; set; } = true;
    public float MetronomeVolume { get; set; } = 0.45f;
    public bool BackingEnabled { get; set; } = true;
    public float BackingVolume { get; set; } = 0.65f;
    public string? SoundFontPath { get; set; }

    public bool GuitarMonitoringEnabled { get; set; } = true;
    public float GuitarMonitorVolume { get; set; } = 0.85f;
    public GuitarTonePreset? FreePlayTone { get; set; }
    public int BestChordsPerMinute { get; set; }
    public bool PlayChordCues { get; set; } = true;
    public bool AutoTuneBeforeSong { get; set; } = true;
    public string? PlayerTuningName { get; set; }

    public AudioConfig ToAudioConfig() => new(
        AudioBackend,
        AudioDeviceId,
        InputChannel,
        SampleRate,
        BufferFrames,
        InputLatencyOffsetMs,
        VideoLatencyOffsetMs);

    public JudgeOptions ToJudgeOptions()
    {
        var baseOpt = JudgeOptions.FromPreset(TimingPreset);
        Tuning? playerTuning = !string.IsNullOrWhiteSpace(PlayerTuningName)
            ? Tuning.Presets.FirstOrDefault(t => string.Equals(t.Name, PlayerTuningName, StringComparison.OrdinalIgnoreCase))
            : null;
        return baseOpt with
        {
            WaitMode = WaitMode,
            ForgiveOctaveErrors = ForgiveOctaves || baseOpt.ForgiveOctaveErrors,
            InputLatencyOffsetMs = InputLatencyOffsetMs,
            PlayerTuning = baseOpt.ForgiveWrongTuning ? playerTuning : null
        };
    }
}

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _settingsPath;

    public SettingsService(string? customDirectory = null)
    {
        string dir = customDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "FretRun");
        Directory.CreateDirectory(dir);
        _settingsPath = Path.Combine(dir, "settings.json");
    }

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                string json = File.ReadAllText(_settingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupted config.
        }

        return new AppSettings();
    }

    public void Save(AppSettings settings)
    {
        try
        {
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(_settingsPath, json);
        }
        catch
        {
            // Avoid crashing UI on unwritable disk.
        }
    }
}
