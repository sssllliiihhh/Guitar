// SPDX-License-Identifier: GPL-3.0-or-later

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FretRun.Audio;
using FretRun.Core;
using FretRun.Engine;

namespace FretRun.App.ViewModels;

public sealed partial class AudioToneChoice(string label, GuitarTonePreset tone) : ObservableObject
{
    public string Label { get; } = label;
    public GuitarTonePreset Tone { get; } = tone;
    [ObservableProperty] private bool _isSelected;
}

public sealed partial class MainWindowViewModel
{
    private readonly Func<CancellationToken, Task<(float[] Samples, int SampleRate)>> _captureOutput;
    private GuitarTonePreset? _beforeAudioMatch;
    private volatile bool _muteMonitorForCapture;

    public bool CanMatchSystemAudio { get; }
    [ObservableProperty] private AudioToneChoice[] _audioMatches = [];
    [ObservableProperty] private string _audioMatchMessage = "";

    private void ResetAudioMatch()
    {
        MatchSystemAudioCommand.Cancel();
        AudioMatches = [];
        AudioMatchMessage = "";
        _beforeAudioMatch = null;
    }

    private void OnManualToneEdit()
    {
        MatchSystemAudioCommand.Cancel();
        AudioMatchMessage = "";
        foreach (var option in AudioMatches) option.IsSelected = false;
    }

    private async Task<(float[] Samples, int SampleRate)> CaptureWithoutGuitarAsync(CancellationToken token)
    {
        _muteMonitorForCapture = true;
        try
        {
            // Let audio already queued at the render device drain before starting loopback.
            if (_liveMonitorBackend is { } backend)
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(100, 2 * backend.ReportedLatencyMs)), token);
            return await Task.Run(() => _captureOutput(token), token);
        }
        finally
        {
            _muteMonitorForCapture = false;
        }
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task MatchSystemAudioAsync(CancellationToken token)
    {
        if (!IsStudioVisible || !CanMatchSystemAudio) return;
        if (IsSessionActive || (IsPreviewPlaying && !IsPreviewPaused))
        {
            AudioMatchMessage = "Остановите игру или поставьте прослушивание FretRun на паузу.";
            return;
        }

        AudioMatchMessage = $"Слушаю звук ПК {SystemAudioCapture.Seconds} с… Звук гитары в FretRun временно отключён.";
        try
        {
            var (samples, rate) = await CaptureWithoutGuitarAsync(token);
            token.ThrowIfCancellationRequested();
            AudioMatchMessage = "Подбираю кабинет, настраиваю усилитель и педали…";
            var match = await Task.Run(() => AudioToneMatcher.Match(samples, rate, token), token);
            token.ThrowIfCancellationRequested();
            if (match is null)
            {
                AudioMatchMessage = "Звука мало. Включите трек на устройстве вывода Windows по умолчанию.";
                return;
            }

            _beforeAudioMatch ??= BuildCurrentTonePreset();
            AudioMatches = [
                new("Автонастройка", match.Adjusted),
                .. match.ClosestPresets.Select(p => new AudioToneChoice(p.Name.Split([" (", " & "], StringSplitOptions.None)[0], p))
            ];
            ChooseAudioMatch(AudioMatches[0]);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            AudioMatchMessage = "";
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                AudioMatchMessage = $"Не удалось подобрать тон. Проверьте выход Windows. {ex.Message}";
        }
    }

    [RelayCommand]
    private void ChooseAudioMatch(AudioToneChoice choice)
    {
        if (!AudioMatches.Contains(choice)) return;
        ApplyTonePresetToControls(choice.Tone);
        UpdateLiveTone();
        foreach (var option in AudioMatches) option.IsSelected = option == choice;
        AudioMatchMessage = "";
        StatusMessage = choice == AudioMatches[0]
            ? $"Тон настроен по звуку ПК на основе «{choice.Tone.Name}»."
            : $"Выбран заводской пресет «{choice.Tone.Name}».";
    }

    [RelayCommand]
    private void UndoAudioMatch()
    {
        if (_beforeAudioMatch is not { } previous) return;
        ResetAudioMatch();
        ApplyTonePresetToControls(previous);
        UpdateLiveTone();
        StatusMessage = "Возвращены настройки до подбора по звуку ПК.";
    }
}
