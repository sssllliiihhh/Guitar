# Внутренний формат песни (FretRun.Core)

Независимо от источника (`.gp`, `.gpx`, `.gp5`, `.gp4`, `.gp3`, MusicXML, alphaTex), `FretRun.Import.TabImporter` нормализует дорожку в единую модель `Song`.

## Соглашение по нумерации струн

- В `FretRun.Core.Tuning` и `ChartNote.StringIndex`:
  - `StringIndex = 0` — **самая низкая струна** (6-я струна, E2 = MIDI 40 в E Standard).
  - `StringIndex = StringCount - 1` — **самая высокая струна** (1-я струна, E4 = MIDI 64 в E Standard).
- Звучащая высота MIDI: `midi = OpenStringMidi[StringIndex] + Capo + Fret`.
- В `HighwayControl` дорожки рисуются в привычном порядке табулатуры (1-я тонкая струна сверху, 6-я толстая снизу).

## Маппинг AlphaTab 1.9 → FretRun

Проверено и зафиксировано в `tests/FretRun.Import.Tests/ImportTests.cs`:
- `Staff.Tuning` в AlphaTab хранит строи от самой высокой струны к самой низкой (`[64, 59, 55, 50, 45, 40]`), поэтому при импорте массив разворачивается в lowest-first.
- `Note.String` в AlphaTab 1-based от самой низкой струны (`1` = 6-я струна, `6` = 1-я струна), следовательно `StringIndex = Note.String - 1`.
- `Note.RealValue` даёт звучащую MIDI-высоту с учётом строя и `Staff.Capo`.
- В синтаксисе `alphaTex` директива `\tuning` указывается от 1-й струны к 6-й (например, `\tuning E4 B3 G3 D3 A2 D2` для Drop D).
- `TempoMapCalculator` пересчитывает тики (PPQ = 960) в секунды с поддержкой смен темпа и размера (`MasterBar.TempoAutomations`).
