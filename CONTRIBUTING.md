# Как внести вклад в FretRun

Спасибо за интерес к проекту!

## Правила репозитория

1. **Лицензия:** каждый `.cs` файл должен начинаться со строки `// SPDX-License-Identifier: GPL-3.0-or-later`.
2. **Никакого пиратского контента и скраперов:**
   - Не добавляйте в репозиторий защищённые авторским правом табулатуры (`.gp`/`.gpx`) или аудиозаписи.
   - Не добавляйте код, скачивающий табы с Songsterr, Ultimate Guitar или других сайтов.
   - Новые чарты в `charts/` должны быть авторскими (CC BY-SA 4.0) или общественным достоянием.
3. **Аудиопоток реального времени (`IAudioProcessor.Process` и callback'и NAudio/ASIO):**
   - Запрещены `new` / аллокации в куче, `lock`, LINQ, `async/await`, логирование и исключения для управления потоком.
   - Все рабочие буферы выделяются заранее; обмен с DSP-потоком идёт через lock-free `SpscRingBuffer`.
4. **Предупреждения = ошибки:** во всех проектах включены `<Nullable>enable</Nullable>` и `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`.

## Перед открытием Pull Request

```powershell
dotnet build FretRun.sln -c Release
dotnet test FretRun.sln -c Release
dotnet run --project tools/FretRun.DspBench/FretRun.DspBench.csproj -c Release -- --ci
```

Изменения в `FretRun.Dsp` не должны ронять метрики `FretRun.DspBench` ниже порогов CI.
