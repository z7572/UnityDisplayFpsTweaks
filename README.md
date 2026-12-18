# UnityDisplayFpsTweaks

通用 Unity BepInEx 插件，用于：
1. **独占/原生全屏转无边框全屏 & 无边框最大化**：
   - 拦截 `Screen.SetResolution` / `Screen.fullScreenMode` / `Screen.fullScreen` 并配合状态监听与 Win32 样式剥离，将全屏模式转为真正的无边框窗口（`Win32BorderlessWindow`），彻底解决按 `Win` 键自动最小化、置顶窗口被遮挡的问题。
   - 支持 **无边框最大化**（`Win32BorderlessMaximized`）：去掉标题栏和边框并自动铺满桌面工作区 `rcWork`，露出任务栏（自动适配底部、顶部、左侧、右侧任意位置的任务栏），并保留游戏内置窗口化模式的正常边框。
   - 支持 **`Alt+Enter` 三态平滑轮换**：通过 Win32 `WndProc` 拦截直接执行 **无边框全屏 → 窗口化 → 无边框最大化 → 无边框全屏** 轮换，避免原生全屏闪烁。
   - 支持 **窗口状态记忆与启动自动恢复**（`RememberDisplayState`）：自动记录当前的显示状态（无边框全屏 / 窗口化 / 无边框最大化）与窗口尺寸至 `BepInEx/config/UnityDisplayFpsTweaks.state`，下次启动游戏时自动恢复。
2. **前后台独立帧率限制 & 垂直同步智能联动**：
   - 可分别为前台与后台设置独立的目标帧率（`ForegroundTargetFps` / `BackgroundTargetFps`）。
   - 默认前台不接管（`-1`，保留游戏自身设置），后台限制为 `60` FPS。
   - `VSyncPolicy = Auto` 时，仅在当前焦点状态启用了手动限帧（`>= 0`）时自动将 `QualitySettings.vSyncCount` 设为 `0`，切回未接管状态时恢复游戏原本的垂直同步设置，解决切后台时 VSync 失效导致帧率飙升的问题。
3. **配置文件热重载**：无任何游戏内 GUI，直接修改 `BepInEx/config/UnityDisplayFpsTweaks.cfg` 保存后即实时生效（`FileSystemWatcher` + 防抖 + 低频时间戳兜底）。

## 目录结构与产物

- `dist/BepInEx6-IL2CPP/UnityDisplayFpsTweaks.dll`：适用于 **BepInEx 6 IL2CPP** 游戏（将其放入游戏目录 `BepInEx/plugins/`）。
- `dist/BepInEx5-Mono/UnityDisplayFpsTweaks.dll`：适用于 **BepInEx 5 Mono** 的现代 Unity 游戏（模块化 UnityEngine 程序集）。
- `dist/BepInEx5-Mono-Legacy/UnityDisplayFpsTweaks.dll`：适用于 **BepInEx 5 Mono** 的旧版 Unity 游戏（单体 `UnityEngine.dll`）。

## 构建

```powershell
dotnet restore
dotnet build -c Release -f net35
```

或：

```powershell
dotnet restore
dotnet build -c Release -f net6.0 -p:GameDir="你的游戏目录"
```

如需一次性同时构建两个版本，可省略 `-f`：

```powershell
dotnet restore
dotnet build -c Release -p:GameDir="你的游戏目录"
```

旧版 Unity Mono 构建（Unity 5.x / 2017.1）：

```powershell
dotnet restore legacy/UnityDisplayFpsTweaks.Legacy.csproj
dotnet build legacy/UnityDisplayFpsTweaks.Legacy.csproj -c Release
```

`PluginInfo.Version` 在编译时由 csproj 的 `<Version>` 自动生成，无需手动同步。

## 配置说明 (`BepInEx/config/UnityDisplayFpsTweaks.cfg`)

首次启动游戏后会自动生成配置文件：

| 配置节 | 键名 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `Display` | `ForceBorderlessFullscreen` | `true` | 是否将全屏模式转换为无边框全屏 |
| `Display` | `BorderlessMethod` | `Win32BorderlessWindow` | `Win32BorderlessWindow`（无边框全屏） / `Win32BorderlessMaximized`（无边框最大化，铺满 `rcWork` 露出任务栏） / `UnityFullScreenWindow`（Unity 原生无边框） |
| `Display` | `EnableAltEnterCycle` | `true` | 是否启用 `Alt+Enter` 三态轮换（无边框全屏 → 窗口化 → 无边框最大化） |
| `Display` | `ForceNativeResolution` | `true` | 转换时是否强制使用当前显示器的桌面原生分辨率 |
| `Display` | `RememberDisplayState` | `true` | 是否记住当前窗口状态并在下次启动游戏时自动恢复 |
| `Display` | `BorderlessCheckIntervalSeconds` | `0.5` | 状态兜底检查间隔（秒） |
| `FrameRate` | `ForegroundTargetFps` | `-1` | 前台目标帧率（`-1` 不接管，`0` 无上限，`>0` 限制帧数） |
| `FrameRate` | `BackgroundTargetFps` | `60` | 后台目标帧率（`-1` 不接管，`0` 无上限，`>0` 限制帧数） |
| `FrameRate` | `VSyncPolicy` | `Auto` | `Auto` / `ForceOff` / `KeepGameSetting` |
| `FrameRate` | `FpsCheckIntervalSeconds` | `0.5` | 帧率与垂直同步状态检查间隔（秒） |
| `ConfigHotReload` | `EnableHotReload` | `true` | 是否开启配置文件修改后免重启实时热重载 |
| `ConfigHotReload` | `DebounceMilliseconds` | `250` | 文件修改防抖延迟（毫秒） |
| `ConfigHotReload` | `FallbackPollSeconds` | `2.0` | 时间戳兜底轮询间隔（秒，`0` 关闭） |
| `Debug` | `VerboseLogging` | `false` | 是否输出详细拦截与切换日志 |
