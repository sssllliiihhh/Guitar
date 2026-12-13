# FretRun

**FretRun** — open-source ритм-игра для ПК в духе Guitar Hero и Rocksmith, но с **настоящей электрогитарой**, подключённой через звуковую карту (аудиоинтерфейс).

Написана полностью на **C# / .NET 10** и **Avalonia UI** (кроссплатформенный аналог WPF: XAML, MVVM, SkiaSharp).

---

## Возможности

- **Настоящая электрогитара через звуковую карту:** WASAPI (Shared / Exclusive) и ASIO (через NAudio), выбор входного канала (In 1 / In 2), настройка буфера и частоты дискретизации.
- **Любые табы Guitar Pro и MusicXML:** импорт `.gp`, `.gpx`, `.gp5`, `.gp4`, `.gp3`, `.xml`, `.musicxml`, `.alphatex` (через AlphaTab), выбор гитарной дорожки, поддержка Drag & Drop.
- **Хайвей на 60–144 FPS:** 6 цветных дорожек-струн, номера ладов, длительность нот, аккордовые рамки с подписями, значки техник, индикатор уровня входа и мини-гриф с подсказкой аппликатуры внизу.
- **Распознавание игры в реальном времени:**
  - детектор атаки (onset) с точностью до ~2–5 мс;
  - определение высоты одиночных нот (YIN + McLeod MPM, диапазон B1–E6, устойчиво к перегрузу);
  - score-informed проверка аккордов (отличает даже разницу в 1 полутон, например Em и E major, и поддерживает пауэр-корды с перегрузом);
  - анализ техник: бенды, слайды, вибрато, hammer-on / pull-off.
- **Режимы тренировки:**
  - **Riff Repeater** — зацикливание секции с замедлением (50–100%) и автоматическим ускорением при чистой игре;
  - **Wait Mode** — песня ждёт, пока вы не сыграете правильную ноту;
  - **Динамическая сложность** (уровни 1–5) — автоматическое упрощение и усложнение по фразам;
  - **Демо-режим** — проигрывание песни встроенной синтетической гитарой (можно посмотреть игру без подключения инструмента).
- **Гитарный стек и вывод в колонки в реальном времени («Тон / Эффекты»):**
  - цепочка эффектов без аллокаций в аудиопотоке: **Noise Gate → Compressor → Педали перегруза** (Clean Boost, Tube Screamer, Rat Distortion, Big Muff Fuzz) **→ Усилители** (Clean Twin, Acoustic Preamp, Blues Tweed, British Crunch, Modern High Gain с 3-полосным EQ и Presence) **→ Эмуляция кабинетов** (1x12, 2x12 Open, 4x12 Vintage 30, 4x12 Modern, Direct Acoustic — FIR IR + резонанс динамика) **→ Chorus/Phaser → Stereo Ping-Pong Delay → Stereo Reverb**;
  - **пресеты для каждой песни:** автоподбор максимально похожего пресета по MIDI-инструменту трека и строю, ручная настройка и сохранение в SQLite отдельно для каждой песни;
  - распознавание нот всегда берёт чистый DI-сигнал *до* эффектов, поэтому хай-гейн и реверб не мешают точности игры.
- **Пошаговый тюнер под строй песни («Тюнер строя»):**
  - автоматически загружает нужный строй и каподастр выбранной песни (E Standard, Eb, D Standard, Drop D, Drop C, Open G, DADGAD и др.);
  - поочерёдно ведёт по струнам (6 → 1), показывает, куда крутить колок (`↑↑ / ↑ / ✓ / ↓ / ↓↓`), сам фиксирует настроенную струну и переходит к следующей;
  - есть кнопка **«🔊 Эталон струны»** для настройки на слух.
- **Бэкинг-трек и метроном:** синтез MIDI через MeltySynth + SoundFont (`.sf2`), библиотека песен и рекорды в SQLite.

---

## Политика по табам и где брать файлы (`.gp` / `.gp5` / `.gpx` / `.musicxml`)

FretRun **не содержит** скраперов и защищённых авторским правом табулатур. Встроенные упражнения в папке `charts/` написаны специально для проекта (CC BY-SA 4.0) или используют мелодии из общественного достояния.

Свои файлы Guitar Pro и MusicXML для личной практики можно найти на официальных площадках (ссылки также доступны прямо в приложении по кнопке **«🌐 Где взять табы ▾»**):
- **Ultimate Guitar** (`https://www.ultimate-guitar.com/`) — крупная база пользовательских табов в формате Guitar Pro (`.gp`, `.gp5`, `.gpx`);
- **Songsterr** (`https://www.songsterr.com/`) — интерактивные табы с экспортом в Guitar Pro;
- **mySongBook** (`https://www.guitar-pro.com/c/10-mysongbook`) — официальный лицензированный каталог `.gp`-файлов от разработчиков Guitar Pro;
- **MuseScore** (`https://musescore.com/sheetmusic/guitar`) — партитуры в формате `.musicxml`.

Скачанные файлы можно перетащить в окно FretRun по одному или сразу целой папкой (**«📁 Импорт папки»**).

---

## Сборка и запуск (Windows)

### В Visual Studio

1. Откройте файл решения **`FretRun.sln`** в Visual Studio (2022 / 2026).
2. Стартовый проект **`FretRun.App`** уже выбран первым — просто нажмите **F5** (или Ctrl+F5).
3. Для консольных утилит `FretRun.Probe` и `FretRun.DspBench` настроены готовые профили запуска (`launchSettings.json`: выбор устройств, тюнер WASAPI/ASIO, замер задержки, бенчмарк CI).
4. Все 27 автотестов доступны в **Test Explorer** (`Test → Run All Tests`).
5. Для визуального предпросмотра `.axaml` (как WPF Designer) установите расширение **Avalonia for Visual Studio** через `Extensions → Manage Extensions`.

### Из командной строки

Требуется [.NET 10 SDK](https://dotnet.microsoft.com/download) (или новее, например .NET 11 SDK с рантаймом .NET 10).

```powershell
# 1. Восстановить NuGet-пакеты и собрать проект
dotnet build FretRun.sln -c Release

# 2. Запустить все автоматические тесты
dotnet test FretRun.sln -c Release

# 3. Запустить десктопное приложение
dotnet run --project src/FretRun.App/FretRun.App.csproj -c Release
```

### Консольные утилиты

```powershell
# Список звуковых карт (WASAPI и ASIO)
dotnet run --project tools/FretRun.Probe/FretRun.Probe.csproj -c Release -- devices

# Живой консольный тюнер
dotnet run --project tools/FretRun.Probe/FretRun.Probe.csproj -c Release -- tune --backend wasapi --channel 0

# Лог распознанных нот и задержек
dotnet run --project tools/FretRun.Probe/FretRun.Probe.csproj -c Release -- onsets

# Бенчмарк качества DSP (используется как гейт в CI)
dotnet run --project tools/FretRun.DspBench/FretRun.DspBench.csproj -c Release -- --ci
```

### Бэкинг-трек (SoundFont)

Чтобы звучали остальные инструменты песни (через MeltySynth), скачайте свободный SoundFont `.sf2`:

```powershell
.\scripts\get-soundfont.ps1
```

И укажите путь к `.sf2` в разделе **Настройки аудио → Файл SoundFont (.sf2)**.

---

## Как подключить электрогитару

Подробная пошаговая инструкция и чек-лист проверки находятся в [docs/HARDWARE_TEST.md](docs/HARDWARE_TEST.md).

---

## Лицензия

Проект распространяется под лицензией **GNU General Public License v3.0 or later** — см. файл [LICENSE](LICENSE).
Встроенные чарты в `charts/` лицензированы под **CC BY-SA 4.0**.
