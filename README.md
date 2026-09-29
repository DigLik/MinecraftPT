# MinecraftPT

Экспериментальный воксельный path tracer на .NET 11, Vulkan 1.3+ и Slang с опциональной интеграцией NVIDIA Streamline (DLSS Ray Reconstruction, DLSS Super Resolution, Reflex, PCL).

## Требования

- Windows x64
- .NET 11 SDK
- Vulkan-совместимый GPU (для DLSS-RR/SR и Reflex требуется NVIDIA RTX)

## Сборка и бинарники NVIDIA Streamline

Проприетарные DLL NVIDIA Streamline/DLSS **не хранятся в репозитории**. При первой сборке на Windows MSBuild автоматически вызывает `scripts/fetch-streamline.ps1`, который:

1. Скачивает официальный архив `streamline-sdk-v2.14.16.zip` с GitHub Releases (`NVIDIA-RTX/Streamline`).
2. Проверяет `SHA-256` архива (при несовпадении сборка останавливается с ошибкой).
3. Извлекает только нужные DLL для `production` (Release) и `development` (Debug) вместе с текстами лицензий (без `nvngx_dlssg.dll`) и удаляет временный zip.
4. Записывает маркер `MinecraftPT.Streamline/binaries/x64/.version`, чтобы повторные сборки пропускали загрузку.

```powershell
dotnet build MinecraftPT.slnx -c Release
dotnet test MinecraftPT.slnx -c Release --no-build
```

Полезные опции:

- Отключить автозагрузку (например, для сборки публичных CI-архивов без перераспространения DLL NVIDIA):
  ```powershell
  dotnet build MinecraftPT.slnx -c Release -p:SkipStreamlineDownload=true
  ```
  При отсутствии DLL движок автоматически запускается в fallback-режиме (линейный blit без DLSS/Reflex). В публичный CI-архив DLL NVIDIA не включаются — вместо них прикладывается `scripts/fetch-streamline.ps1`, который конечный пользователь запускает с флагом `-Flat`, чтобы скачать бинарники напрямую у NVIDIA в `binaries/x64/`:
  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File scripts/fetch-streamline.ps1 -Flat
  ```
- Ручная загрузка / обновление бинарников:
  ```powershell
  pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/fetch-streamline.ps1 -Force
  ```

## Лицензии

- Исходный код MinecraftPT распространяется под лицензией [MPL-2.0](LICENSE.txt).
- Исходный код NVIDIA Streamline имеет лицензию MIT, однако предсобранные бинарники `nvngx_dlss*.dll` и `sl.*.dll` скачиваются пользователем напрямую из официальных релизов `NVIDIA-RTX/Streamline` под условиями лицензии NVIDIA RTX/DLSS SDK и **не** включены в этот репозиторий.
- `WinPixEventRuntime.dll` (только для `Debug`) распространяется Microsoft и также загружается скриптом из официального архива вместе с `winpixeventruntime-LICENSE.md`.
- Spatiotemporal blue noise текстура `stbn_rgba_128x128x128.bin` генерируется детерминированно собственным инструментом `MinecraftPT.StbnGenerator` (Void-and-Cluster) и распространяется под лицензией проекта [MPL-2.0](LICENSE.txt).
