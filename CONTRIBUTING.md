# Contributing to Clip Cutter

Спасибо за интерес к развитию **Clip Cutter**!

## Требования для разработки

- **Windows 10 / 11 (x64)**
- **[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)**
- **FFmpeg & FFprobe** (в `PATH` или установленные через `winget install Gyan.FFmpeg`)
- **`libmpv-2.dll`** — скачивается командой:
  ```powershell
  .\desktop\scripts\download-libmpv.ps1
  ```

## Сборка и тестирование

```powershell
# Сборка решения
dotnet build .\desktop\ClipCutter.slnx

# Прогон всех тестов (unit + автономные FFmpeg lavfi-тесты)
dotnet test .\desktop\ClipCutter.slnx --no-build
```

> Интеграционные тесты сами генерируют короткие синтетические клипы во временной папке с помощью `FFmpeg lavfi` (`SyntheticMediaFixture`), поэтому никаких локальных видеофайлов для запуска тестов не требуется.

## Правила кода и архитектуры

1. **Изоляция логики в `ClipCutter.Core`:** построители аргументов FFmpeg (`ExportArgumentBuilder`, `ComposeArgumentBuilder`), матрица совместимости и сервисы не должны зависеть от Avalonia/UI.
2. **Без привязки к локальной среде:** никаких абсолютных путей пользователей, личных данных или хардкода конкретной модели GPU.
3. **Скрытые процессы на Windows:** все запуски внешних утилит (`ffmpeg`, `ffprobe`, `winget`) выполняются с `CreateNoWindow = true`.
4. **Обработка ошибок:** не оставлять пустых `catch { }` и незащищённых `async void`; логировать через `AppLogger`.
5. **Чистая сборка:** перед открытием PR убедитесь, что `dotnet build` проходит с **0 предупреждений** и **0 ошибок**, а `dotnet test` полностью зелёный.

## Подача Pull Request

1. Создайте ветку от `main` (`feat/...`, `fix/...`, `docs/...`).
2. Добавьте unit- и (при необходимости) `lavfi` интеграционные тесты на новую функциональность или исправленный баг.
3. Обновите `CHANGELOG.md` (раздел `[Unreleased]`), если изменения заметны пользователям.
4. Откройте PR с кратким описанием мотивации и результатов проверки.
