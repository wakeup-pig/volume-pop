# VolumePop

A lightweight Windows 11 style volume flyout for the system tray. Built with C# / WPF (.NET 8) + NAudio.

![platform](https://img.shields.io/badge/platform-Windows%2011%20x64-0078D4)
![license](https://img.shields.io/badge/license-MIT-green)

## Features

- **Windows 11 style tray flyout** — slides up beside the taskbar, real-time DWM acrylic, follows the light / dark theme automatically.
- **Speaker & microphone rows** — press anywhere on a slider (track or thumb), hold and slide to adjust continuously; wheel step and mute buttons; percentages never flash to 0.
- **Per-app volume rows** — every audio session on the current output, named like Task Manager; click the icon to mute, hover + wheel to adjust, and a live activity meter glows on the slider while the app plays sound.
- **Device bar** — switch the default speaker / microphone from an animated dropdown menu; app volumes are remembered per output device.
- **Tray icon & interactions** — the icon mirrors volume / mute like the native speaker; left click toggles the panel, middle click runs the configured action (mute by default), wheel changes volume with a compact OSD, right click opens the menu (Settings / Windows Sound settings / Exit).
- **Notifications** — wheel volume OSD and device-switch toast, both optional in settings.
- **Settings page** — auto start, hide the "System sounds" / "Wallpaper" rows, wheel step, middle-click action, notification toggles, five global hotkeys.
- **Misc** — creates desktop / Start-menu shortcuts on first launch (never rewritten by later versions), single instance, settings in `%AppData%\VolumePop\settings.json`, configurable hidden apps.

## Recent updates

- **v1.1.6** — switching speaker / microphone from the device dropdown no longer stutters the menu's close animation.
- **v1.1.5** — volume sliders accept press-and-slide from anywhere on the track (not just the thumb); tray middle-click mute sends a single tray notification with no icon delay.
- **v1.1.4** — fixed a one-frame flash when the open animation finished; clicking blank space collapses the panel instantly while keeping the slide / fade animation; card corners rounded 8 px to match the acrylic corner.

## Download / 下载

See [Releases](../../releases) / 见 Releases 页面：

| File / 文件 | Notes / 说明 |
| --- | --- |
| `VolumePop.exe` | Self-contained single file (recommended, no .NET install needed) / 自包含单文件（推荐，无需安装 .NET） |
| `VolumePop-lite.exe` | ~1–2 MB, needs .NET 8 Desktop Runtime / 依赖框架（需安装 .NET 8 桌面运行时） |

## Build / 构建

Pushes to `main` build both variants; pushing a `v*` tag publishes a release under that tag. / 推送到 `main` 会构建两个变体；推送 `v*` 标签会按该标签发布 Release。

```powershell
dotnet publish src/VolumePop/VolumePop.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
```

## License / 许可

MIT

---

## 中文说明

轻量的 Windows 11 风格系统托盘音量弹窗，使用 C# / WPF (.NET 8) + NAudio 构建。

### 功能

- **Win11 风格托盘弹窗**：从任务栏旁滑出，实时 DWM 亚克力毛玻璃，自动跟随系统深浅色主题。
- **扬声器 / 麦克风行**：滑块按在轨道任意位置（不只是圆点）按住即可左右滑动连续调节；支持滚轮步进与静音按钮；百分比不会闪 0。
- **应用音量行**：列出当前输出设备上的所有应用音量（任务管理器式命名）；点图标静音、悬停滚轮调节；应用发声时滑块上有实时活动光带。
- **设备栏**：通过带动效的下拉菜单切换默认扬声器 / 麦克风；各应用音量按输出设备分别记忆。
- **托盘图标与交互**：图标与原生扬声器一致地反映音量 / 静音；左键开合面板、中键执行设置的动作（默认为静音）、滚轮调节并显示音量 OSD、右键菜单（设置 / 声音设置 / 退出）。
- **通知**：滚轮音量 OSD 与设备切换 Toast，均可在设置中关闭。
- **设置页**：开机自启、隐藏“系统声音” / “Wallpaper”行、滚轮步进、中键动作、通知开关、五个全局快捷键。
- **其它**：首次启动创建桌面 / 开始菜单快捷方式（后续版本不会改写）；单实例；配置存于 `%AppData%\VolumePop\settings.json`；可配置隐藏应用。

### 最近更新

- **v1.1.6** — 设备下拉菜单切换扬声器 / 麦克风时，小弹窗收起动画全程流畅不卡顿。
- **v1.1.5** — 音量滑块按在轨道任意位置按住即可左右滑动调节（不再只限圆点）；托盘中键静音只发一次托盘通知，图标刷新不再延迟。
- **v1.1.4** — 修复展开动画结束的一帧闪屏；点击空白处立即收起且保留滑动淡出动效；卡片四角圆角 8 px，与亚克力圆角对齐。