# VolumePop

A lightweight Windows 11 style volume flyout for the system tray. Built with C# / WPF (.NET 8) + NAudio.

![platform](https://img.shields.io/badge/platform-Windows%2011%20x64-0078D4)
![license](https://img.shields.io/badge/license-MIT-green)

## Features

- **Tray flyout** above the taskbar (right side), light / dark palette follows the Windows theme automatically.
- **Per-app volume rows**: every audio session on the current output device is listed (no inner scrollbar, the panel grows to fit).
  - Click an app icon → mute / unmute that app.
  - Drag the slider or **hover + mouse wheel** → adjust that row by 5%.
- **Speaker volume row** and **microphone volume row** with mute buttons and wheel support.
- **Bottom device bar**: microphone switch (left) and speaker switch (right); menus open upward and mark the active device with a green dot.
- **Per-output-device memory**: application volumes / mute states are remembered separately for each output device and re-applied when you switch.
- **Settings** (gear): auto start with Windows, show "System sounds" row, version / check update, reset to defaults.
- Tray: left click toggles panel, middle click mutes speaker, right click menu (open / settings / exit).
- Single instance, settings stored in `%AppData%\VolumePop\settings.json`.

## Download

See [Releases](../../releases):

| File | Notes |
| --- | --- |
| `VolumePop.exe` | Self-contained single file (recommended, no .NET install needed) |
| `VolumePop-lite.exe` | Framework-dependent single file (~1–2 MB, requires .NET 8 Desktop Runtime) |

## Build (GitHub Actions)

Every push to `main` builds both variants and refreshes the `v1.0.0` release.
Pushing a `v*` tag publishes a release under that tag. All compilation happens on GitHub Actions — nothing needs to be installed locally.

Local build (optional):

```powershell
dotnet publish src/VolumePop/VolumePop.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
```

## License

MIT
