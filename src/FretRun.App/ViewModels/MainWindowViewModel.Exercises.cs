// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FretRun.App.Services;
using FretRun.Core;
using FretRun.Dsp;
using FretRun.Engine;

namespace FretRun.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    public bool IsExercisesVisible => ActiveScreen == "Exercises";
    public IReadOnlyList<ExerciseSet> Exercises => ExerciseSet.All;
    [ObservableProperty] private ExerciseSet _selectedExercise = ExerciseSet.All[0];
    [ObservableProperty] private bool _showFingering = true;
    [ObservableProperty] private string _exerciseFeedback = "Нажмите «Начать» и сыграйте показанный аккорд.";
    [ObservableProperty] private bool _exerciseMistake;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ExerciseAction)), NotifyPropertyChangedFor(nameof(CanSkipExercise))]
    private bool _exerciseRunning;

    private int _cardIndex;
    private ExerciseCard[] _cards = ExerciseSet.All[0].Cards;
    private int _hits;
    private int _retries;
    private int _cardMistakes;
    public bool ShowSprintHint => SelectedExercise.IsSprint && _cardMistakes >= 5;
    private readonly TimeProvider _exerciseClock;
    private readonly ChordCuePlayer _chordCues = new();
    private DispatcherTimer? _sprintTimer;
    private long _startedAt;
    private const int RoundSeconds = 60;
    private int _secondsLeft = RoundSeconds;
    private bool _sprintFinished;
    [ObservableProperty] private bool _playChordCues = true;
    public int SprintBest => _settings.BestChordsPerMinute;
    public int SprintHits => _hits;
    public string SprintPrompt => ExerciseRunning ? ExerciseCard.Name : "?";
    public bool CanSkipExercise => !SelectedExercise.IsSprint || ExerciseRunning;
    private SongPreviewPlayer? _exerciseExample;
    public string ExampleAction => _exerciseExample is null ? "Пример" : "Стоп";
    private ExerciseCard _exerciseCard = ExerciseSet.All[0].Cards[0];

    public ExerciseCard ExerciseCard => _exerciseCard;
    public bool ExerciseComplete => SelectedExercise.IsSprint ? _sprintFinished : _cardIndex == _cards.Length;
    public string ExerciseAction => ExerciseRunning ? (SelectedExercise.IsSprint ? "Завершить" : "Пауза") : ExerciseComplete ? "Повторить"
        : _cardIndex > 0 ? "Продолжить" : "Начать";
    public string ExerciseStep => SelectedExercise.IsSprint ? $"{_secondsLeft / 60}:{_secondsLeft % 60:00}"
        : ExerciseComplete ? "Готово" : $"{_cardIndex + 1} из {_cards.Length}";
    public string ExerciseNext => _cardIndex + 1 < _cards.Length
        ? $"Далее    {_cards[_cardIndex + 1].Name}" : "Последняя карточка";
    public string ExerciseScore => $"Верно  {_hits}     Повторы  {_retries}     Пропуски  {_cardIndex - _hits}";
    public double ExerciseProgress => SelectedExercise.IsSprint ? 100d * _secondsLeft / RoundSeconds : 100d * _cardIndex / _cards.Length;

    partial void OnPlayChordCuesChanged(bool value)
    {
        if (!value) _chordCues.Stop();
        else PlayCurrentChord();
        _settings.PlayChordCues = value;
        _settingsService.Save(_settings);
    }

    private void PlayCurrentChord()
    {
        if (!PlayChordCues || !SelectedExercise.IsSprint || !ExerciseRunning) return;
        _chordCues.Play(ExerciseCard.Strum(.65));
    }

    private void StartSprint()
    {
        UpdateExerciseCard();
        _startedAt = _exerciseClock.GetTimestamp();
        _sprintTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _sprintTimer.Tick += OnSprintTick;
        _sprintTimer.Start();
    }

    private void StopSprintClock()
    {
        if (_sprintTimer is null) return;
        _sprintTimer.Stop();
        _sprintTimer.Tick -= OnSprintTick;
        _sprintTimer = null;
        _chordCues.Stop();
    }

    private void OnSprintTick(object? sender, EventArgs e) => CheckSprintTime();

    private bool CheckSprintTime()
    {
        if (_sprintTimer is null) return true;
        int remaining = Math.Max(0, RoundSeconds - (int)_exerciseClock.GetElapsedTime(_startedAt).TotalSeconds);
        if (remaining == _secondsLeft) return true;
        _secondsLeft = remaining;
        OnPropertyChanged(nameof(ExerciseStep));
        OnPropertyChanged(nameof(ExerciseProgress));
        if (remaining > 0) return true;
        FinishSprint();
        return false;
    }

    private void FinishSprint()
    {
        StopLiveMonitor();
        _sprintFinished = true;
        ExerciseFeedback = _secondsLeft > 0 ? "Раунд завершён досрочно. Рекорд не изменился." : "Минута прошла!";
        if (_secondsLeft == 0 && _hits > SprintBest)
        {
            _settings.BestChordsPerMinute = _hits;
            _settingsService.Save(_settings);
            OnPropertyChanged(nameof(SprintBest));
            ExerciseFeedback = "Новый личный рекорд!";
        }
        UpdateExerciseCard();
    }

    partial void OnSelectedExerciseChanged(ExerciseSet value)
    {
        _cards = value.Cards;
        ResetExercise();
    }

    [RelayCommand]
    private void ShuffleExercise()
    {
        if (!SelectedExercise.CanShuffle) return;
        _cards = [.. SelectedExercise.Cards];
        Random.Shared.Shuffle(_cards);
        ResetExercise();
    }

    [RelayCommand]
    private void ToggleExample()
    {
        if (_exerciseExample is not null)
        {
            StopExample();
            return;
        }
        if (!IsExercisesVisible || ExerciseComplete || SelectedExercise.IsSprint) return;
        if (ExerciseRunning) StopLiveMonitor();
        var player = new SongPreviewPlayer();
        _exerciseExample = player;
        player.PlaybackEnded += () => Dispatcher.UIThread.Post(() =>
        {
            if (player == _exerciseExample) StopExample();
        });
        player.LoadSong(ExerciseCard.Example(), TonePresetLibrary.CleanSparkle, enableBacking: false);
        player.SetVolume(GuitarMonitorVolume);
        player.Play();
        if (!player.HasSpeakerOutput)
        {
            StopExample();
            ExerciseFeedback = "Не удалось открыть аудиовыход. Проверьте настройки звука.";
            return;
        }
        OnPropertyChanged(nameof(ExampleAction));
        ExerciseFeedback = ExerciseCard.Midi.Length == 1 ? "Послушайте ноту и повторите её."
            : "Сначала звучат отдельные струны, затем весь аккорд.";
    }

    private void StopExample()
    {
        if (_exerciseExample is null) return;
        _exerciseExample.Dispose();
        _exerciseExample = null;
        OnPropertyChanged(nameof(ExampleAction));
        ExerciseFeedback = $"Нажмите «{ExerciseAction}» и сыграйте {ExerciseCard.Name}.";
    }

    private void UpdateExerciseCard()
    {
        _cardMistakes = 0;
        OnPropertyChanged(nameof(ShowSprintHint));
        if (!ExerciseComplete)
        {
            Volatile.Write(ref _exerciseCard, _cards[_cardIndex % _cards.Length]);
            PlayCurrentChord();
        }
        OnPropertyChanged(nameof(SprintPrompt));
        OnPropertyChanged(nameof(CanSkipExercise));
        OnPropertyChanged(nameof(SprintHits));
        OnPropertyChanged(nameof(ExerciseCard));
        OnPropertyChanged(nameof(ExerciseComplete));
        OnPropertyChanged(nameof(ExerciseAction));
        OnPropertyChanged(nameof(ExerciseStep));
        OnPropertyChanged(nameof(ExerciseNext));
        OnPropertyChanged(nameof(ExerciseProgress));
        OnPropertyChanged(nameof(ExerciseScore));
    }

    [RelayCommand]
    private void ResetExercise()
    {
        StopExample();
        if (ExerciseRunning) StopLiveMonitor();
        _cardIndex = _hits = _retries = 0;
        _sprintFinished = false;
        _secondsLeft = RoundSeconds;
        if (SelectedExercise.IsSprint)
        {
            _cards = [.. SelectedExercise.Cards];
            Random.Shared.Shuffle(_cards);
        }
        ExerciseMistake = false;
        ExerciseFeedback = SelectedExercise.IsSprint ? "Сыграйте как можно больше аккордов за минуту."
            : "Нажмите «Начать» и играйте в своём темпе.";
        UpdateExerciseCard();
    }

    [RelayCommand]
    private void ToggleExercise()
    {
        if (!IsExercisesVisible) return;
        StopExample();
        if (ExerciseRunning)
        {
            if (SelectedExercise.IsSprint)
            {
                if (CheckSprintTime()) FinishSprint();
            }
            else StopLiveMonitor();
            return;
        }
        if (ExerciseComplete) ResetExercise();
        StartLiveMonitor(GuitarMonitoringEnabled, isExercise: true);
        if (ExerciseRunning && SelectedExercise.IsSprint) StartSprint();
        ExerciseMistake = !ExerciseRunning;
        ExerciseFeedback = ExerciseRunning ? "Слушаю гитару. Сыграйте то, что на карточке."
            : "Нет входа. Проверьте устройство и канал в разделе «Аудио».";
    }

    [RelayCommand]
    private void SkipExerciseCard()
    {
        if (ExerciseComplete || (SelectedExercise.IsSprint && (!ExerciseRunning || !CheckSprintTime()))) return;
        StopExample();
        ExerciseMistake = false;
        ExerciseFeedback = $"Пропущено · {ExerciseCard.Name}";
        AdvanceExercise();
    }

    private void AdvanceExercise()
    {
        _cardIndex++;
        if (SelectedExercise.IsSprint && _cardIndex % _cards.Length == 0)
        {
            Random.Shared.Shuffle(_cards);
            if (_cards[0] == ExerciseCard) (_cards[0], _cards[1]) = (_cards[1], _cards[0]);
        }
        if (ExerciseComplete)
        {
            if (ExerciseRunning) StopLiveMonitor();
            ExerciseFeedback = _hits == _cardIndex ? "Все карточки сыграны! Попробуйте без схемы."
                : $"Сыграно {_hits} из {_cardIndex}. Попробуйте ещё раз без пропусков.";
        }
        UpdateExerciseCard();
    }

    private void CheckExerciseHop(ExerciseDetector detector, float[] hop, CancellationToken token)
    {
        var card = Volatile.Read(ref _exerciseCard);
        if (detector.ProcessHop(hop, card.Midi) is not { } attempt) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested || !ReferenceEquals(card, ExerciseCard) || !CheckSprintTime()) return;
            ExerciseMistake = !attempt.Correct;
            if (attempt.Correct)
            {
                _hits++;
                ExerciseFeedback = $"Верно · {card.Name}   ✓";
                AdvanceExercise();
                return;
            }

            _retries++;
            _cardMistakes++;
            if (_cardMistakes == 5) OnPropertyChanged(nameof(ShowSprintHint));
            OnPropertyChanged(nameof(ExerciseScore));
            ExerciseFeedback = ShowSprintHint ? "Поставьте пальцы по схеме и сыграйте ещё раз."
                : SelectedExercise.IsSprint ? "Не совпало. Попробуйте ещё раз."
                : attempt.HeardMidi > 0
                ? $"Слышу {MusicTheory.MidiToNoteName(attempt.HeardMidi)}. Нужна нота {card.Name}."
                : attempt.MatchedNotes < card.Midi.Length
                    ? $"Слышу {attempt.MatchedNotes} из {card.Midi.Length} нот. Проверьте, все ли струны звучат."
                    : "Проверьте лады и заглушите лишние струны. Попробуйте ещё раз.";
        });
    }
}
