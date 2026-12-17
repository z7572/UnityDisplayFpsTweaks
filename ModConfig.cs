using BepInEx.Configuration;

namespace UnityDisplayFpsTweaks;

/// <summary>
/// Controls how QualitySettings.vSyncCount is managed alongside targetFrameRate.
/// </summary>
public enum VSyncOverrideMode
{
    /// <summary>
    /// Automatically force vSyncCount = 0 while an active FPS cap (>= 0) is applied,
    /// and restore the game's original vSyncCount when unmanaged (-1).
    /// </summary>
    Auto,

    /// <summary>
    /// Always force vSyncCount = 0 regardless of focus or target FPS.
    /// </summary>
    ForceOff,

    /// <summary>
    /// Never modify QualitySettings.vSyncCount.
    /// </summary>
    KeepGameSetting
}

/// <summary>
/// Controls how fullscreen is converted when ForceBorderlessFullscreen is enabled.
/// </summary>
public enum BorderlessMode
{
    /// <summary>
    /// Run Unity in Windowed mode with Win32 WS_POPUP borderless window bounds matching the full monitor.
    /// Prevents Unity/DXGI from auto-minimizing on Win-key/Alt-Tab and allows topmost overlays above the game.
    /// </summary>
    Win32BorderlessWindow,

    /// <summary>
    /// Run Unity in Windowed mode with Win32 WS_POPUP borderless window bounds matching the monitor work area (rcWork),
    /// leaving the Windows taskbar visible regardless of taskbar edge (bottom/top/left/right).
    /// </summary>
    Win32BorderlessMaximized,

    /// <summary>
    /// Use Unity's built-in FullScreenMode.FullScreenWindow directly.
    /// </summary>
    UnityFullScreenWindow
}

/// <summary>
/// Wraps BepInEx ConfigEntry bindings and exposes strongly typed settings.
/// </summary>
internal sealed class ModConfig
{
    private readonly ConfigEntry<bool> _forceBorderlessFullscreen;
    private readonly ConfigEntry<BorderlessMode> _borderlessMethod;
    private readonly ConfigEntry<bool> _enableAltEnterCycle;
    private readonly ConfigEntry<bool> _forceNativeResolution;
    private readonly ConfigEntry<bool> _rememberDisplayState;
    private readonly ConfigEntry<float> _borderlessCheckIntervalSeconds;

    private readonly ConfigEntry<int> _foregroundTargetFps;
    private readonly ConfigEntry<int> _backgroundTargetFps;
    private readonly ConfigEntry<VSyncOverrideMode> _vSyncPolicy;
    private readonly ConfigEntry<float> _fpsCheckIntervalSeconds;

    private readonly ConfigEntry<bool> _enableHotReload;
    private readonly ConfigEntry<int> _debounceMilliseconds;
    private readonly ConfigEntry<float> _fallbackPollSeconds;

    private readonly ConfigEntry<bool> _verboseLogging;

    public ModConfig(ConfigFile config)
    {
        File = config;

        _forceBorderlessFullscreen = config.Bind(
            "Display",
            "ForceBorderlessFullscreen",
            true,
            "将全屏模式转换为无边框全屏，窗口化模式保持不变。\n" +
            "Convert fullscreen modes to Borderless Fullscreen. Windowed mode is left untouched.");

        _borderlessMethod = config.Bind(
            "Display",
            "BorderlessMethod",
            BorderlessMode.Win32BorderlessWindow,
            "默认全屏转换目标模式：Win32BorderlessWindow = 无边框全屏（窗口模式+去除Win32边框铺满整个屏幕，推荐）；Win32BorderlessMaximized = 无边框最大化（去掉标题栏和边框并铺满桌面工作区，露出任意方向任务栏）；UnityFullScreenWindow = Unity原生FullScreenWindow。\n" +
            "Default target mode when game enters fullscreen: Win32BorderlessWindow = borderless fullscreen (Windowed + stripped Win32 borders covering full monitor, recommended); Win32BorderlessMaximized = borderless maximized (no titlebar/borders, fills rcWork leaving taskbar visible on any edge); UnityFullScreenWindow = native Unity FullScreenWindow.");

        _enableAltEnterCycle = config.Bind(
            "Display",
            "EnableAltEnterCycle",
            true,
            "启用 Alt+Enter 三态轮换：无边框全屏 -> 窗口化 -> 无边框最大化 -> 无边框全屏（仅在 ForceBorderlessFullscreen=true 时生效）。\n" +
            "Enable Alt+Enter 3-state cycling: Borderless Fullscreen -> Windowed -> Borderless Maximized -> Borderless Fullscreen (active when ForceBorderlessFullscreen=true).");

        _forceNativeResolution = config.Bind(
            "Display",
            "ForceNativeResolution",
            true,
            "转为无边框全屏时，强制使用当前所在显示器的桌面原生分辨率（忽略游戏内设置的较低分辨率）；无边框最大化模式下则自动适配当前工作区 rcWork 尺寸。\n" +
            "When converting to Borderless Fullscreen, force the current monitor's native desktop resolution; in Borderless Maximized mode, matches monitor work area (rcWork).");

        _rememberDisplayState = config.Bind(
            "Display",
            "RememberDisplayState",
            true,
            "记住当前窗口状态（无边框全屏、窗口化、无边框最大化），并在下次启动游戏时自动恢复。\n" +
            "Remember the current display state (Borderless Fullscreen, Windowed, Borderless Maximized) and automatically restore it on next game startup.");

        _borderlessCheckIntervalSeconds = config.Bind(
            "Display",
            "BorderlessCheckIntervalSeconds",
            0.5f,
            new ConfigDescription(
                "显示模式与窗口边框兜底检查间隔（秒），防止游戏原生代码或异步切屏还原样式，同时自动适配任务栏位置变化。\n" +
                "Fallback polling interval (seconds) to ensure borderless state, window style, and taskbar work-area bounds persist.",
                new AcceptableValueRange<float>(0.1f, 10.0f)));

        _foregroundTargetFps = config.Bind(
            "FrameRate",
            "ForegroundTargetFps",
            -1,
            new ConfigDescription(
                "游戏处于前台聚焦时的目标帧率。-1 = 不接管（保留游戏默认/垂直同步设置）；0 = 不限制帧率；> 0 = 限制为指定帧数。\n" +
                "Target FPS when the game window is focused. -1 = do not override game setting; 0 = unlimited; > 0 = cap FPS.",
                new AcceptableValueRange<int>(-1, 1000)));

        _backgroundTargetFps = config.Bind(
            "FrameRate",
            "BackgroundTargetFps",
            60,
            new ConfigDescription(
                "游戏切到后台失去焦点时的目标帧率。-1 = 不接管；0 = 不限制帧率；> 0 = 限制为指定帧数。\n" +
                "Target FPS when the game window loses focus (in background). -1 = do not override; 0 = unlimited; > 0 = cap FPS.",
                new AcceptableValueRange<int>(-1, 1000)));

        _vSyncPolicy = config.Bind(
            "FrameRate",
            "VSyncPolicy",
            VSyncOverrideMode.Auto,
            "垂直同步联动策略：Auto = 当当前前/后台状态启用手动限帧 (>= 0) 时自动关闭垂直同步 (vSyncCount = 0)，切回 -1 时恢复游戏原本的垂直同步；ForceOff = 始终强制关闭垂直同步；KeepGameSetting = 不修改垂直同步。\n" +
            "Auto = disable VSync while a manual FPS cap (>= 0) is active and restore the game's VSync when set to -1; ForceOff = always disable VSync; KeepGameSetting = never touch VSync.");

        _fpsCheckIntervalSeconds = config.Bind(
            "FrameRate",
            "FpsCheckIntervalSeconds",
            0.5f,
            new ConfigDescription(
                "帧率与垂直同步状态兜底检查间隔（秒）。\n" +
                "Fallback interval (seconds) to re-verify targetFrameRate and vSyncCount.",
                new AcceptableValueRange<float>(0.1f, 10.0f)));

        _enableHotReload = config.Bind(
            "ConfigHotReload",
            "EnableHotReload",
            true,
            "是否开启配置文件热重载（修改并保存此 .cfg 文件后无需重启游戏即可实时生效）。\n" +
            "Automatically reload this .cfg file when modified on disk without restarting the game.");

        _debounceMilliseconds = config.Bind(
            "ConfigHotReload",
            "DebounceMilliseconds",
            250,
            new ConfigDescription(
                "检测到文件改动后的防抖延迟（毫秒），避免编辑器分步写入导致读取不完整。\n" +
                "Delay (milliseconds) after a file change event before reloading, to avoid partial writes.",
                new AcceptableValueRange<int>(50, 5000)));

        _fallbackPollSeconds = config.Bind(
            "ConfigHotReload",
            "FallbackPollSeconds",
            2.0f,
            new ConfigDescription(
                "低频文件修改时间兜底轮询间隔（秒），防止 FileSystemWatcher 漏掉事件；设为 0 可关闭轮询兜底。\n" +
                "Low-frequency file timestamp check interval (seconds) as a fallback if FileSystemWatcher misses an event. 0 = disable polling fallback.",
                new AcceptableValueRange<float>(0.0f, 60.0f)));

        _verboseLogging = config.Bind(
            "Debug",
            "VerboseLogging",
            false,
            "是否输出详细的显示模式、Win32 窗口样式、帧率与垂直同步切换日志。\n" +
            "Log intercepted display mode, Win32 window style, FPS, and VSync transitions.");

        // Refresh comment headers on disk while keeping all user-edited values intact.
        config.Save();
    }

    public ConfigFile File { get; }

    public bool ForceBorderlessFullscreen => _forceBorderlessFullscreen.Value;
    public BorderlessMode BorderlessMethod => _borderlessMethod.Value;
    public bool EnableAltEnterCycle => _enableAltEnterCycle.Value;
    public bool ForceNativeResolution => _forceNativeResolution.Value;
    public bool RememberDisplayState => _rememberDisplayState.Value;
    public float BorderlessCheckIntervalSeconds => _borderlessCheckIntervalSeconds.Value;

    public int ForegroundTargetFps => _foregroundTargetFps.Value;
    public int BackgroundTargetFps => _backgroundTargetFps.Value;
    public VSyncOverrideMode VSyncPolicy => _vSyncPolicy.Value;
    public float FpsCheckIntervalSeconds => _fpsCheckIntervalSeconds.Value;

    public bool EnableHotReload => _enableHotReload.Value;
    public int DebounceMilliseconds => _debounceMilliseconds.Value;
    public float FallbackPollSeconds => _fallbackPollSeconds.Value;

    public bool VerboseLogging => _verboseLogging.Value;
}
