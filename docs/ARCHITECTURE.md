# Архитектура FretRun

## Общая схема

```mermaid
flowchart TB
    subgraph UI["FretRun.App (Avalonia 12 + MVVM + SkiaSharp 3)"]
        V["Экраны (.axaml)"]
        HW["HighwayControl (ICustomDrawOperation, 60–144 fps)"]
        DB["LibraryRepository (SQLite)"]
    end

    subgraph Engine["Ядро (C# / .NET 10)"]
        IMP["FretRun.Import (AlphaTab → Song + MIDI)"]
        IO["FretRun.Audio (WASAPI / ASIO / File)"]
        RB["SpscRingBuffer (lock-free)"]
        DSP["FretRun.Dsp (Onset + YIN/MPM + ChordVerifier + Techniques)"]
        J["FretRun.Core.Judge + DifficultyGenerator"]
        SYN["FretRun.Synth (MeltySynth + Metronome)"]
        CLK["SongClock (единые аудио-часы)"]
    end

    IMP --> J
    IMP --> SYN
    IO -- "сэмплы гитары" --> RB --> DSP --> J
    SYN --> IO
    IO --> CLK
    CLK --> J
    CLK -- "интерполяция времени" --> HW
    J -- "Channel<JudgeEvent>" --> HW
```

## Потоковая модель и правила RT-безопасности

1. **Аудио-callback (`IAudioProcessor.Process` в `WasapiBackend` / `AsioBackend`):**
   - Никаких `new`/аллокаций в куче, `lock`, LINQ, `async`, логирования.
   - Пишет входной моно-канал в предвыделенный `SpscRingBuffer`, смешивает бэкинг (`MeltySynth`) и метроном в выходной буфер и продвигает `SongClock` на число обработанных сэмплов.
2. **Выделенный DSP/Judge поток (`GameSession.DspLoop`, `ThreadPriority.Highest`):**
   - Забирает хопы по 128 сэмплов (~2.67 мс @ 48 кГц).
   - На время игровой сессии включается `GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency`.
   - События `JudgeEvent` отправляются в UI через `Channel<JudgeEvent>`.
3. **UI-поток (Avalonia):**
   - Читает интерполированное время из `SongClock.GetInterpolatedSeconds()` в цикле `TopLevel.RequestAnimationFrame`.
   - Все `SKPaint` и `SKFont` в `HighwayControl` предвыделены и переиспользуются между кадрами.

## Бюджет задержки и разделение времени/высоты

Период самой низкой струны E2 (82.4 Гц) составляет 12.1 мс (B1 = 16.2 мс), поэтому для надёжного определения высоты YIN требуется окно ~34–36 мс.
FretRun разделяет эти две задачи:
- **Момент попадания** берётся от `OnsetDetector` (уточнение фронта энергии внутри хопа даёт медианную погрешность < 1 мс на синтетике и ~3–5 мс вживую).
- **Высота ноты** подтверждается через ~34–36 мс после атаки.
- **Аккорды** проверяются `ChordVerifier` через ~105 мс после начала бряцания по окну `[onset+41ms .. onset+105ms]`, чтобы все струны успели прозвучать, но оценка тайминга всё равно считается по исходному `onset`.
