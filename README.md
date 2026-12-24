# VolumePop

A lightweight Windows 11 style volume flyout for the system tray. Built with C# / WPF (.NET 8) + NAudio.

![platform](https://img.shields.io/badge/platform-Windows%2011%20x64-0078D4)
![license](https://img.shields.io/badge/license-MIT-green)

## Features

- **Tray flyout** above the taskbar (right side). It slides up from the taskbar's top edge while fading in and slides back down when closing, with a fast lift-off / soft landing easing like the native flyouts; the bottom device menus also open upward. Light / dark palette follows the Windows theme automatically.
- **Tray icon** behaves like the native speaker: speaker with a cross when muted, plain speaker at 0 %, then 1 / 2 / 3 highlighted arcs for low (1–33 %), medium (34–66 %) and loud (67–100 %) volume; arcs that are not active stay visible in dim grey instead of disappearing. Its colour follows the Windows light / dark theme (dark glyph on a light taskbar, white glyph on a dark taskbar). The icon and the open panel follow volume changes from any source (keys, system slider, other apps) in real time.
- **Per-app volume rows**: every audio session on the current output device is listed (no inner scrollbar, the panel grows to fit). Rows use a fixed order — Latin / digit names first A–Z, then Chinese names by pinyin — and disappear within a second when the app exits.
  - Click an app icon → mute / unmute that app; the icon gets a mute badge, dims, and its slider / percentage grey out.
  - Drag the slider or **hover + mouse wheel** → adjust that row by the configured wheel step (1–5 %, default 3 %).
  - **Live activity meter**: while an app is producing sound, a soft band on its volume slider rises with the audio level and eases back when it goes quiet, with a bright leading head that makes the motion obvious in both light and dark mode; peaks are taken across every audio session of the app (so apps like Edge that spread audio over helper processes animate correctly).
  - Sessions are grouped by executable and named like Task Manager / the Windows mixer (e.g. WeGame, Microsoft Edge, 网易云音乐); idle background helpers without a window are left out.
- **Speaker volume row** and **microphone volume row** with mute buttons and wheel support; muting one greys out its slider and percentage just like an app row; volume readings never flash to 0 % on a transient COM failure.
- **Bottom device bar**: microphone switch (left) and speaker switch (right), each shown with its glyph + current device name; clicking a switch opens its device menu upward (slide + fade) and clicking the same switch again, or anywhere outside, plays the matching slide-down + fade exit before closing (picking the other switch switches menus). The menu is exactly as wide as the switch that opened it and lists each device as glyph + short name ("K02BS", "EDIFIER M30" — the generic 扬声器 / 麦克风 prefix is dropped), sorted the same way (Latin A–Z, then Chinese by pinyin); the active device carries a green dot and names wider than the menu scroll sideways. Switching the device from this menu does not raise the device-switch toast. Switching the output device while the panel is open glides the panel height to the new row count instead of snapping.
- **Per-output-device memory**: application volumes / mute states are remembered separately for each output device and re-applied when you switch.
- **Settings** (gear): auto start with Windows, hide the "System sounds" row, hide the "Wallpaper" (Wallpaper Engine) row — all three are ON by default; tray wheel step (1–5 %, default 3 %); middle-click action on the tray icon (mute–unmute, default / switch to the next output device); notifications with two switches — **音量调节提示** (the floating volume OSD shown while changing the speaker volume with the tray wheel / middle-click, default ON) and **设备切换提示** (device-switch toast, default ON); **快捷键** with two global hotkey boxes — click a box, press a combination (Ctrl / Alt / Shift / Win + key, or F1–F24), Backspace clears, Esc cancels — to switch to the next output / input device from anywhere. Rows use short single-line titles only, with a native Windows type hierarchy (Segoe UI Variable, title / group header / row levels). Reset to defaults is a soft red pill button in the top-right of the settings header and asks for confirmation in a themed in-panel dialog with a warning badge. Switching pages slides the incoming page over the outgoing one on its opaque card surface while the window height glides between the two layouts — no cross-fade ghost and no blank frame.
- **Tray**: left click opens the panel when hidden and closes it when open; middle click runs the action chosen in settings (mute / unmute the speaker by default, or switch to the next output device); **scrolling the mouse wheel over the tray icon** changes the speaker volume by the configured step and shows a compact native-style volume readout (glyph · progress bar · percentage) centred on the tray icon and fading out after about two seconds; right click opens a Windows 11 style rounded menu (themed, soft shadow, hover highlight) with *设置*, *声音设置* (opens Windows' own Sound settings page) and *退出*. The tray icon's hover tooltip yields to both popups.
- **Device-switch notification**: switching the default speaker or microphone shows a compact bottom-right pill (156 × 42, device glyph + name) that follows the theme (light in light mode, native #2C2C2C in dark mode); it only names the side that changed. While the main volume page is open the toast is suppressed (the page shows the change itself), on the settings page it still appears, and opening the panel dismisses any visible toast immediately.
- **Desktop & Start-menu shortcuts**: the first launch creates `VolumePop.lnk` on the desktop and in the Start-menu programs folder, pointing at the running exe with its embedded app icon; if the exe is moved to a new location the shortcuts are refreshed on the next start.
- **Theme**: light / dark surfaces mirror the native Windows flyouts (dark card #282828, OSD / toast #2C2C2C, controls #353535, track #9A9A9C); every popup switches live when Windows changes theme, and slider fills, switches, selections, the OSD fill and live-meter tints all follow the user's Windows accent / theme colour (base accent in light mode, its light variant in dark mode) and update when it changes. Typography uses Segoe UI Variable (native Windows 11 text/display faces) with a clear title / group / row hierarchy.
- **Fast logon start**: the tray icon goes up first, the heavier one-time work runs at idle priority, ReadyToRun images cut JIT time, and the tray registration retries if the taskbar is not ready yet — so the app is already running by the time the desktop is unlocked.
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
