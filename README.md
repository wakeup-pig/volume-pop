# VolumePop

A lightweight Windows 11 style volume flyout for the system tray. Built with C# / WPF (.NET 8) + NAudio.

![platform](https://img.shields.io/badge/platform-Windows%2011%20x64-0078D4)
![license](https://img.shields.io/badge/license-MIT-green)

## Features

- **Tray flyout** above the taskbar (right side). It slides up from the taskbar's top edge and slides back down when closing; the bottom device menus also open upward. Light / dark palette follows the Windows theme automatically.
- **Tray icon** behaves like the native speaker: speaker with a cross when muted, plain speaker at 0 %, then 1 / 2 / 3 highlighted arcs for low (1–33 %), medium (34–66 %) and loud (67–100 %) volume; arcs that are not active stay visible in dim grey instead of disappearing. Its colour follows the Windows light / dark theme (dark glyph on a light taskbar, white glyph on a dark taskbar). The icon and the open panel follow volume changes from any source (keys, system slider, other apps) in real time.
- **Per-app volume rows**: every audio session on the current output device is listed (no inner scrollbar, the panel grows to fit).
  - Click an app icon → mute / unmute that app; the icon gets a mute badge, dims, and its slider / percentage grey out.
  - Drag the slider or **hover + mouse wheel** → adjust that row by the configured wheel step (1–5 %, default 3 %).
  - Sessions are grouped by executable and named like Task Manager / the Windows mixer (e.g. WeGame, Microsoft Edge, 网易云音乐); idle background helpers without a window are left out.
  - Optional "仅显示正在发声的应用" filter lists only apps that are actually playing audio.
- **Speaker volume row** and **microphone volume row** with mute buttons and wheel support; volume readings never flash to 0 % on a transient COM failure.
- **Bottom device bar**: microphone switch (left) and speaker switch (right), each shown with its glyph + current device name; menus open upward and mark the active device with a green dot.
- **Per-output-device memory**: application volumes / mute states are remembered separately for each output device and re-applied when you switch.
- **Settings** (gear): auto start with Windows, hide the "System sounds" row, hide the "Wallpaper" (Wallpaper Engine) row — all three are ON by default; "仅显示正在发声的应用"; tray wheel step (1–5 %, default 3 %); middle-click action on the tray icon (do nothing / mute–unmute, default / switch to the next output device); device-switch notification; reset to defaults. Switches use a soft sliding animation. Changing pages slides one page out and the other in while the window height glides instead of snapping.
- **Tray**: left click opens the panel when hidden and closes it when open; middle click runs the action chosen in settings (mute / unmute the speaker by default, or switch to the next output device); **scrolling the mouse wheel over the tray icon** changes the speaker volume by the configured step and shows a compact native-style volume readout (glyph · progress bar · percentage) that fades out after about two seconds; right click opens a Windows 11 style rounded menu (themed, soft shadow, hover highlight) with only *设置* and *退出*.
- **Device-switch notification** (opt-in, off by default): switching the default speaker or microphone shows a small bottom-right card with just the glyph and name of the device that changed — only the speaker when the output changed, only the microphone when the input changed.
- **Desktop & Start-menu shortcuts**: the first launch creates `VolumePop.lnk` on the desktop and in the Start-menu programs folder, pointing at the running exe with its embedded app icon; if the exe is moved to a new location the shortcuts are refreshed on the next start.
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
