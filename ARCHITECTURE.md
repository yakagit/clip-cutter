# Архитектура Clip Cutter

> Стек: **C# (.NET 10 LTS) + Avalonia UI 12 + FluentAvalonia 3 + `libmpv` (D3D11/OpenGL) + FFmpeg / FFprobe**  
> Детали выбора технологий и ADR см. в [docs/TECH_STACK.md](docs/TECH_STACK.md).

---

## 1. Структура решения (`desktop/ClipCutter.slnx`)

```text
clip-cutter/
├── .github/workflows/
│   ├── ci.yml                           # Сборка и тесты на windows-latest
│   └── release.yml                      # Portable ZIP + Inno Setup установщик
├── docs/
│   └── TECH_STACK.md                    # Стек технологий и ADR
├── desktop/
│   ├── ClipCutter.slnx                  # Решение .NET 10
│   ├── Directory.Build.props            # Общие параметры сборки и версия
│   ├── Directory.Packages.props         # Централизованные версии NuGet
│   ├── installer/
│   │   └── ClipCutter.iss               # Скрипт установщика Inno Setup (per-user, без прав админа)
│   ├── scripts/
│   │   ├── download-ffmpeg.ps1          # Автозагрузка проверенных ffmpeg.exe и ffprobe.exe (9.1)
│   │   ├── download-libmpv.ps1          # Автозагрузка универсальной libmpv-2.dll (x86_64)
│   │   └── install-shortcuts.ps1        # Ярлыки и контекстное меню Проводника (HKCU)
│   └── src/
│       ├── ClipCutter.Core/             # Бизнес-логика, FFmpeg/FFprobe, настройки, безопасность путей
│       ├── ClipCutter.Media/            # P/Invoke libmpv, контроллер плеера с fallback, HWND host
│       ├── ClipCutter.App/              # Avalonia 12 UI, ViewModels, Skia-таймлайн, диалоги
│       └── ClipCutter.Tests/            # xUnit: unit-тесты и автономные lavfi интеграционные тесты
├── ARCHITECTURE.md
├── CHANGELOG.md
├── CONTRIBUTING.md
├── LICENSE
└── README.md
```

---

## 2. Модули и ключевые сервисы

### `ClipCutter.Core`
Чистая библиотека без зависимостей от UI (`net10.0`):
- **`HardwareCapabilitiesService`** — запрашивает доступные кодеры FFmpeg и выполняет быстрый 1-кадровый smoke-test для аппаратных энкодеров (`NVENC`, `AMF`, `QSV`, `CUDA pipeline`) с кэшированием результата и безопасным fallback на CPU.
- **`FfmpegLocator` + `FfmpegInstallerService`** — поиск `ffmpeg.exe`, `ffprobe.exe` и `libmpv-2.dll` (ручные настройки → папка приложения → `%LocalAppData%\ClipCutter\bin` → `PATH` / реестр Windows → WinGet / системные пути), диагностика (`DiagnoseAsync`) и прямая автозагрузка проверенных бинарников FFmpeg с проверкой SHA-256 и прогресс-баром без WinGet.
- **`FfprobeService`** — извлечение метаданных видео и аудио, включая 10-bit, HDR (`smpte2084` / `arib-std-b67` / `bt2020`), поворот кадра (`Rotation`) и VFR.
- **`FormatCompatibility`** — матрица совместимости контейнеров (`MP4`, `MKV`, `WebM`, `MOV`, `GIF`), видео- и аудиокодеков, автоподбор расширений и чётных размеров кадра.
- **`ExportArgumentBuilder` + `VideoExporter`** — детерминированный построитель команд FFmpeg (Stream Copy, Hybrid Copy, CUDA Full, CPU Decode + HW Encode, CPU Software, Multi-Segment Middle Cuts, 2-pass GIF Palette) и раннер с каскадным fallback, проверкой свободного места на диске, прогрессом (`-progress pipe:1`) и отменой (`CancellationToken`).
- **`AudioTrackGraphBuilder` + `AudioStemExporter` + `AudioPreviewCacheService`** — мультидорожечный аудиодвижок: независимая обрезка краёв и глушение интервалов на каждой дорожке, регулировка громкости и `Fade In/Out`, наложение внешних аудиофайлов с привязкой к таймлайну, маршрутизация вывода («Свести в микс» или «Раздельные аудиодорожки» внутри `MP4`/`MKV`/`MOV`/`WebM`), однопроходная выгрузка дорожек в отдельные аудиофайлы (`WAV`/`FLAC`/`MP3`/`M4A`/`Opus`) и генерация выровненных превью-дорожек для `libmpv`.
- **`BlurFilter` + `BlurPreview`** — построитель фильтров размытия (`gblur`) и сплошной заливки (`drawbox`) с выравниванием по чётным границам цветности, пересчётом координат для повёрнутых видео в `libmpv`, поддержкой многосегментных экспортов и `Merge / PiP`, а также извлечением кадра предпросмотра строго в оперативную память без записи в дисковый кэш.
- **`ComposeArgumentBuilder` + `VideoComposeService`** — склейка нескольких клипов (`FastConcat` demuxer для совместимых клипов или универсальный `filter_complex` с нормализацией, `anullsrc`-тишиной и `xfade`/`acrossfade`-переходами) и многослойное наложение видео (PiP / Overlay с позициями, масштабом, прозрачностью, окном появления `between(t,...)` и `adelay` + `amix`).
- **`SettingsService` + `RecentClipsService` + `ActiveFoldersWatcher`** — атомарное хранение конфигурации в `%LocalAppData%\ClipCutter\settings.json`, сканирование произвольного набора активных папок (защита от циклов симлинков, исключение папки вывода, фильтрация и сортировка) и живое обновление через `FileSystemWatcher` с дебаунсом.
- **`FilmstripService`, `WaveformService`, `SizeEstimator`, `HistoryStore`** — раскадровка с дисковым кэшем, аудиоволна, прогноз итогового размера и история экспортов.
- **`PathSafety`, `Timecode`, `AppLogger`** — защита от зарезервированных имён Windows (`CON`/`NUL`/`COM1`..), path traversal и `MAX_PATH`; генерация уникальных выходных путей; ротируемое файловое логирование в `%LocalAppData%\ClipCutter\logs\`.

### `ClipCutter.Media`
- **`LibMpvNative`** — тонкий P/Invoke через `[LibraryImport]` без сторонних обёрток.
- **`MpvPlayerController`** — управление воспроизведением, точным посекундным/покадровым поиском, зацикливанием `[In..Out]` и каскадным fallback рендерера (`gpu-next/d3d11` → `gpu/d3d11` → `gpu/opengl` → `opengl/cpu`).
- **`MpvVideoHost`** — `NativeControlHost`, передающий Win32 `HWND` в `libmpv`.

### `ClipCutter.App`
- **`MainWindow` / `MainWindowViewModel`** — главный экран: боковая панель активных папок, плеер + транспортная панель, правая панель экспорта и пакетной очереди, кастомный мультидорожечный Skia-контрол **`TimelineControl`**.
- **`BlurWindow` / `RegionCanvas`** — интерактивный редактор областей размытия и чёрной заливки с рисованием/перемещением рамок, покадровой навигацией и предпросмотром результата.
- **`ComposeWindow` / `ComposeViewModel`** — окно «Склейка и Наложение (Merge / PiP)» с поддержкой импорта текущего отрезка из редактора, настройки слоёв и отслеживания прогресса.
- **`FirstRunWizardWindow` & `SettingsWindow` / `SettingsViewModel`** — 3-шаговый мастер первого запуска и окно настроек активных папок, инструментов и GPU.
- **`ErrorDialogWindow`** — глобальный перехватчик необработанных ошибок (`AppDomain`, `TaskScheduler`, `Dispatcher.UIThread`) с копированием диагностического лога.
- **`WindowsShellHelper`** — безопасное открытие проводника и копирование файла в буфер обмена (`CF_HDROP`) с ретраями `OpenClipboard`.

---

## 3. Потоки данных и надёжность

1. **Открытие видео:** `MpvPlayerController.LoadFile` стартует воспроизведение мгновенно; параллельно в фоне запускаются `FfprobeService`, `WaveformService` и `FilmstripService` с отменой предыдущей задачи при переключении клипа.
2. **Рендеринг и откат (Fallback):** при сбое `CUDA Full` конвейера `VideoExporter` автоматически повторяет попытку через `CPU Decode + HW Encode`, а при сбое аппаратного энкодера — через программный CPU-кодер. Аналогичный fallback применяется в `VideoComposeService`.
3. **Скрытый запуск процессов на Windows:** все дочерние процессы (`ffmpeg`, `ffprobe`, `winget`) запускаются с `CreateNoWindow = true` и перенаправленными потоками — без всплывающих окон консоли.
4. **Автономное тестирование:** интеграционные тесты в `ClipCutter.Tests` генерируют короткие синтетические клипы через `FFmpeg lavfi` (`SyntheticMediaFixture`) во временной папке и не зависят от локальных медиафайлов разработчика.
