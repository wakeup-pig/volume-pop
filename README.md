# VolumePop

A lightweight Windows 11 style volume flyout for the system tray. Built with C# / WPF (.NET 8) + NAudio.

![platform](https://img.shields.io/badge/platform-Windows%2011%20x64-0078D4)
![license](https://img.shields.io/badge/license-MIT-green)

## Features

- **Windows 11 style flyout** — a fixed 408×480 panel rises from just above the taskbar (12 px gap) with a slide + fade animation, real-time DWM acrylic blur, native rounded corners, soft shadow and a 1 px hairline border. Follows the light / dark theme and system accent color; theme switches never close the panel.
- **Speaker & microphone rows** — press anywhere on a slider's track (not just the thumb), hold and slide to adjust continuously; hover + wheel steps by 1–5 % (configurable); per-row mute button; values stay in sync with the system and never flash to 0; muted rows gray out slider and number.
- **Per-app volume mixer** — lists every app playing audio on the current output, named like Task Manager and sorted A–Z (Chinese by pinyin). Click an app's icon to mute it (icon dims with a badge), hover + wheel to adjust, and a continuous activity meter glows across the slider while the app is actually playing sound. Exited apps fade out within about a second and the panel height glides to fit.
- **Device bar** — bottom chips show speaker / microphone with short device names (e.g. K02BS, EDIFIER M30). Clicking a chip opens an animated dropdown above it listing all devices of that side, with a green dot on the active one and marquee scrolling for long names; app volume levels are remembered per output device.
- **Tray icon** — a native-style speaker glyph that mirrors volume and mute from any source (media keys, system slider, other mixers): arcs follow the volume level (0 % none; 1–33 / 34–66 / 67–100 % = one / two / three arcs), inactive arcs stay gray, tint adapts to light / dark taskbars, tooltip shows `Speaker (device): xx%`.
- **Tray interactions** — left click toggles the panel; middle click runs the configured action (mute / unmute by default) with zero delay applied the moment you press; wheel adjusts volume with a compact OSD centered above the icon (auto-hides in ~2 s, never replays its animation while you keep rolling); right click opens a rounded Win11 menu (Settings / Windows Sound settings / Exit).
- **Notifications** — the wheel volume OSD and the device-switch toast (a small pill at the bottom-right that dodges the open panel) are both optional in settings; while the main panel is visible they get out of the way automatically.
- **Settings page** — same width as the volume panel with four tabs (General / Tray / Notifications / Hotkeys): auto start on boot, hide the "System sounds" / "Wallpaper" rows, wheel step size, middle-click action, notification toggles, five global hotkeys (press to capture, conflict-aware, right-click to reset), and a "Restore defaults" button with an in-panel confirmation card.
- **Lightweight & tidy** — tray icon up in ~0.4 s, ~0 % idle CPU, ~30 MB working set while hidden; single instance; desktop / Start-menu shortcuts are created once on first launch and never rewritten by later versions; empty audio sessions (e.g. Logitech G HUB's lighting service) are auto-hidden and configurable.

## Recent updates

- **v1.2.2** — the game dismissal and the entrance keep their full animation again: a click outside the panel while a game owns the foreground starts the normal slide-down collapse immediately (recognition is still instant — the foreground guard, mouse hook and button poll all fire within tens of milliseconds) instead of popping out of existence; and the open animation is now driven on the UI thread so the acrylic backdrop can never lag behind the card content over a game (the volume rows no longer appear before the white card "opens").
- **v1.2.0** — clicking outside the panel over a game (e.g. Game for Peace PC) now dismisses it on the spot with no delay: any outside click landing on an elevated (administrator / anti-cheat) window hides the panel instantly on every path — mouse hook or fallback — the fallback polls on its own thread so a busy UI thread over a fullscreen game can no longer slow the detection, and the panel hit test no longer relies on `WindowFromPoint` (it cannot see layered WPF windows).
- **v1.1.9** — clicking outside the panel while a game (e.g. Game for Peace PC) is in the foreground now dismisses it immediately instead of after a short delay: the outside-click fallback finishes the hide on the spot when another window owns the foreground, and a composition-frame heartbeat ends the close at once whenever the animation is not actually being rendered.
- **v1.2.1** — clicking into a game (e.g. Game for Peace PC) now dismisses the panel as fast as clicking the desktop: the panel also watches the foreground window while open, and the instant a higher-integrity (administrator / anti-cheat) window takes the foreground — which every click into the game does — the panel hides at once (single-digit milliseconds), independent of the mouse hook, button polling or WPF activation events. Clicks on ordinary desktop windows still slide out smoothly.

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

- **Win11 风格弹窗**：固定 408×480 面板从任务栏上方 12 px 处滑入升起（滑动 + 淡入动效），DWM 实时亚克力毛玻璃、原生圆角、柔和投影与 1 px 细描边；自动跟随系统深浅色主题与主题色，切换主题时弹窗绝不收起。
- **扬声器 / 麦克风行**：滑块按在轨道任意位置（不只是圆点）按住即可左右滑动连续调节；悬停滚轮按步长（1–5%，可设置）调节；每行带静音按钮；数值与系统实时同步、绝不闪 0；静音时滑块与数字置灰。
- **应用音量行**：列出当前输出设备上所有正在发声的应用，按任务管理器方式命名、A–Z 排序（中文按拼音）。点应用图标静音（图标淡化 + 静音角标）、悬停滚轮调节；应用真正发声时滑块上有连续律动光带；应用退出约 1 秒内淡出、面板高度平滑收合。
- **设备栏**：底部 chip 显示扬声器 / 麦克风的短设备名（如 K02BS、EDIFIER M30）。点击 chip 在其上方弹出带动效的设备菜单，列出该侧全部设备：当前设备带绿点、超长名字跑马灯滚动；各应用音量按输出设备分别记忆。
- **托盘图标**：原生风格喇叭字形，实时反映任意来源的音量 / 静音（媒体键、系统滑块、其它混音器）：按音量档显示弧线（0% 无弧、1–33 / 34–66 / 67–100% 一 / 二 / 三弧），未激活弧线保持灰色；颜色随浅 / 深任务栏自适应；悬停提示「扬声器 (设备名): xx%」。
- **托盘交互**：左键开合面板；中键执行设置的动作（默认静音 / 取消静音），按下瞬间即生效、零延迟；滚轮调节音量并在图标正上方弹出紧凑 OSD（约 2 秒自动隐藏、连续滚动不重播动画）；右键打开 Win11 圆角菜单（设置 / 声音设置 / 退出）。
- **通知**：滚轮音量 OSD 与设备切换提示（右下角小胶囊，会避让打开的面板）均可在设置中开关；主面板可见时它们自动让位。
- **设置页**：与音量页等宽、四标签导航（通用 / 托盘 / 通知 / 快捷键）：开机自启、隐藏「系统声音」/「Wallpaper」行、滚轮步进、中键动作、通知开关、五个全局快捷键（点击捕获、冲突自动清理、右键重置）、恢复默认（面板内确认卡）。
- **轻量与干净**：托盘图标约 0.4 秒出现、空闲 CPU 约 0%、隐藏后工作集约 30 MB；单实例；首次启动创建桌面 / 开始菜单快捷方式且后续版本永不改写；空音频会话（如罗技 G HUB 灯效服务）自动隐藏、可在配置中增删。

### 最近更新

- **v1.2.2** — 游戏里点击空白处恢复完整的下滑收起动效、展开动效与桌面一致：点击识别仍然即时（前台守卫 / 鼠标钩子 / 按键轮询几十毫秒内触发），收起一律走原本的滑动淡出动画、不再原地消失；展开动画改由 UI 线程逐帧驱动并在同一回合同步亚克力底窗，游戏负载下白底窗不会再落后于内容（不会先出现音量条、白卡后开）。
- **v1.2.0** — 游戏（如和平精英 PC）画面上点击面板外空白处现在当场消失、完全无延迟：凡是落在高权限（管理员 / 反作弊）窗口上的外部点击，无论来自全局鼠标钩子还是兜底轮询，一律立即收起面板；外部点击兜底改到独立线程轮询，全屏游戏下 UI 线程再忙也不会拖慢检测；面板命中判断改看 UI 线程维护的卡片屏幕矩形，不再依赖看不见 WPF 分层窗口的 `WindowFromPoint`。
- **v1.1.9** — 游戏（如和平精英 PC）在前台时，点击面板外的空白处立即收起、不再延迟：外部点击兜底路径在其它窗口占据前台时当场完成隐藏；同时监听合成帧心跳，收起动画实际未被渲染时立即结束收起。
- **v1.2.1** — 游戏（如和平精英 PC）里点击空白处现在与桌面点击一样快：面板打开期间同时监视前台窗口，一旦高权限（管理员 / 反作弊）窗口夺走前台（点击游戏必然如此）立即收起（个位数毫秒），不依赖鼠标钩子、按键轮询或 WPF 激活事件；点击普通桌面窗口仍保留滑动淡出动效。
