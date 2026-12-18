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

### 本地多游戏自动部署（`.csproj.user`）

1. 将 [UnityDisplayFpsTweaks.csproj](UnityDisplayFpsTweaks.csproj) 末尾注释中的完整 `<Project>...</Project>` 模板复制到项目根目录的 `UnityDisplayFpsTweaks.csproj.user`（该文件已被 git 忽略）。
2. 将 `<GameDir>` 改为一个用于 IL2CPP 编译引用的游戏目录。
3. 在 `<ItemGroup>` 中按游戏类型添加或修改 `GameDeploy` 条目，可配置多个目录：

| `Kind` | 对应构建 | 适用游戏 |
| --- | --- | --- |
| `Il2Cpp` | 主项目 `net6.0` | BepInEx 6 IL2CPP |
| `Mono` | 主项目 `net35` | BepInEx 5 Mono（现代 Unity） |
| `LegacyMono` | Legacy 项目 `net35` | BepInEx 5 Mono（Unity 5.x / 2017.1） |

Legacy 项目会导入同一份 `.csproj.user`，因此一份列表即可覆盖三种构建。保留模板中的 `DeployToLocalGame` Target，无需修改。

模板节选（完整内容见 csproj 注释，通常只需修改路径和 `Kind`；`DeployToGame` 控制是否启用自动部署）：

```xml
<PropertyGroup>
  <GameDir Condition="'$(GameDir)' == ''">PATH_TO_YOUR_IL2CPP_GAME</GameDir>
  <DeployToGame Condition="'$(DeployToGame)' == ''">true</DeployToGame>
</PropertyGroup>

<ItemGroup>
  <GameDeploy Include="PATH_TO_YOUR_IL2CPP_GAME" Kind="Il2Cpp" />
  <GameDeploy Include="PATH_TO_YOUR_MODERN_MONO_GAME" Kind="Mono" />
  <GameDeploy Include="PATH_TO_YOUR_LEGACY_MONO_GAME" Kind="LegacyMono" />
</ItemGroup>
```

配置完成后，还原并构建整个解决方案，构建产物会自动复制到所有匹配 `Kind` 且存在 `BepInEx\plugins` 目录的游戏的 `BepInEx\plugins\UnityDisplayFpsTweaks.dll`：

```powershell
dotnet restore UnityDisplayFpsTweaks.sln
dotnet build UnityDisplayFpsTweaks.sln -c Release
```

- 构建单个项目时，只部署该项目的构建类型：主项目负责 `Il2Cpp` 与 `Mono`，Legacy 项目负责 `LegacyMono`。
- 设置 `<DeployToGame>false</DeployToGame>` 或传入 `-p:DeployToGame=false` 可关闭自动部署。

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
