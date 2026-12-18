using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using UnityEngine;

namespace UnityDisplayFpsTweaks;

/// <summary>
/// Coordinates borderless fullscreen, borderless maximized (rcWork), Alt+Enter 3-state cycling,
/// foreground/background FPS caps, VSync management, and live configuration reloading.
/// </summary>
internal sealed class DisplayAndFpsController : IDisposable
{
    private const int ModeExclusiveFullScreen = 0;
    private const int ModeFullScreenWindow = 1;
    private const int ModeWindowed = 3;
    private const float StartupRestoreGraceSeconds = 2.0f;

#if !LEGACY_UNITY
    private static readonly bool HasFullScreenMode = ResolveFullScreenModeAvailable();
    private static readonly bool HasSetResolutionFullScreenMode = ResolveSetResolutionFullScreenModeAvailable();
#endif

    private readonly ModConfig _config;
    private readonly ManualLogSource _log;
    private readonly ConfigHotReloader _hotReloader;
    private readonly DisplayStateStore _stateStore;

    private bool _isApplyingDisplay;
    private bool _isQueryingDisplay;
    private bool _isApplyingFps;

    private ActiveDisplayState _activeState = ActiveDisplayState.Windowed;
    private bool _lastAppliedForceBorderless;
    private BorderlessMode _lastAppliedBorderlessMethod;
    private bool _lastAppliedForceNativeResolution;
    private bool _gameWantsFullscreen;
    private int _targetBorderlessWidth;
    private int _targetBorderlessHeight;
    private int _lastNormalWindowWidth;
    private int _lastNormalWindowHeight;
    private bool _startupRestoreActive;
    private bool _startupAppliedOnce;
    private ActiveDisplayState _startupTargetState = ActiveDisplayState.Windowed;
    private int _startupSavedWindowedWidth;
    private int _startupSavedWindowedHeight;
    private float _startupRestoreUntil = -1f;
    private bool _wasAltEnterDown;
    private float _lastAltEnterRealtime = -10f;
    private float _win32EnforceUntil = -1f;
    private float _pendingRestoreBordersUntil = -1f;
    private float _nextDisplayCheckTime;
    private float _displayCooldownUntil;
    private float _pendingDisplayVerifyTime = -1f;

    private bool _lastFocused;
    private int _gameRequestedVSyncCount;
    private int _gameRequestedTargetFrameRate;
    private bool _modOverrodeVSync;
    private bool _modOverrodeTargetFps;
    private float _nextFpsCheckTime;
    private bool _initialized;
    private bool _disposed;

    public DisplayAndFpsController(ModConfig config, ManualLogSource log)
    {
        _config = config;
        _log = log;
        _hotReloader = new ConfigHotReloader(config, log, OnConfigReloaded);
        _stateStore = new DisplayStateStore(config.File.ConfigFilePath, log);
    }

    public static DisplayAndFpsController Instance { get; private set; }

    public void Initialize()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        Instance = this;

        _lastFocused = SafeGetIsFocused();
        _gameRequestedVSyncCount = SafeGetVSyncCount();
        _gameRequestedTargetFrameRate = SafeGetTargetFrameRate();
        _gameWantsFullscreen = SafeGetRealFullScreen();
        _activeState = _gameWantsFullscreen ? GetDefaultFullscreenState() : ActiveDisplayState.Windowed;
        _lastAppliedForceBorderless = _config.ForceBorderlessFullscreen;
        _lastAppliedBorderlessMethod = _config.BorderlessMethod;
        _lastAppliedForceNativeResolution = _config.ForceNativeResolution;

        bool hasSavedWindowedSize = false;
        if (_config.RememberDisplayState &&
            _stateStore.TryLoad(out ActiveDisplayState savedState, out int savedW, out int savedH))
        {
            if (IsReasonableWindowedSize(savedW, savedH))
            {
                _lastNormalWindowWidth = savedW;
                _lastNormalWindowHeight = savedH;
                hasSavedWindowedSize = true;
            }

            if (savedState == ActiveDisplayState.Windowed || _config.ForceBorderlessFullscreen)
            {
                _startupRestoreActive = true;
                _startupAppliedOnce = false;
                _startupTargetState = savedState;
                _startupSavedWindowedWidth = savedW;
                _startupSavedWindowedHeight = savedH;
            }

            _log.LogInfo($"Loaded saved display state: {savedState} ({savedW}x{savedH})");
        }

        if (!_startupRestoreActive)
        {
            CaptureCurrentWindowedSizeIfNormal();
        }
        else if (!hasSavedWindowedSize)
        {
            CaptureCurrentWindowedSizeIfNormal(allowDuringStartupRestore: true);
        }

        HarmonyPatches.Install(_log);
        MonitorHelper.SyncAltEnterHook(_config.ForceBorderlessFullscreen && _config.EnableAltEnterCycle);

        _log.LogInfo(
            $"Initialized (Borderless={_config.ForceBorderlessFullscreen}, Method={_config.BorderlessMethod}, " +
            $"AltEnterCycle={_config.EnableAltEnterCycle}, NativeRes={_config.ForceNativeResolution}, " +
            $"RememberState={_config.RememberDisplayState}, FgFPS={_config.ForegroundTargetFps}, " +
            $"BgFPS={_config.BackgroundTargetFps}, VSync={_config.VSyncPolicy}, HotReload={_config.EnableHotReload}).");
        _log.LogInfo($"Initial display state: {GetDisplayStateSummary()}");

        EvaluateFpsAndVSync(forceLog: true);

        float now = SafeGetRealtimeSinceStartup();
        if (_startupRestoreActive)
        {
            if (MonitorHelper.HasGameWindow())
            {
                ApplyStartupSavedState(now);
            }
        }
        else
        {
            EnsureBorderlessState(forceCheck: true);
        }

        _nextDisplayCheckTime = now + _config.BorderlessCheckIntervalSeconds;
        _nextFpsCheckTime = now + _config.FpsCheckIntervalSeconds;
    }

    public void Tick()
    {
        if (!_initialized)
        {
            return;
        }

        float now = SafeGetRealtimeSinceStartup();
        _hotReloader.Tick(now);

        bool shouldHookAltEnter = _config.ForceBorderlessFullscreen && _config.EnableAltEnterCycle;
        if (shouldHookAltEnter && !MonitorHelper.IsWndProcHookInstalled)
        {
            MonitorHelper.SyncAltEnterHook(true);
        }

        bool focused = SafeGetIsFocused();
        if (focused != _lastFocused)
        {
            _lastFocused = focused;
            _wasAltEnterDown = false;
            if (_config.VerboseLogging)
            {
                _log.LogInfo($"Focus changed -> {(focused ? "Foreground" : "Background")}");
            }

            EvaluateFpsAndVSync(forceLog: true);
            if (focused)
            {
                EnsureBorderlessState(forceCheck: true);
            }
        }

        if (shouldHookAltEnter)
        {
            if (MonitorHelper.TryConsumeAltEnterPress())
            {
                AdvanceAltEnterCycle();
            }
            else if (focused && !MonitorHelper.IsWndProcHookInstalled)
            {
                // Fallback edge detection if WndProc subclassing could not attach yet.
                bool altEnterNow = MonitorHelper.IsAltEnterCurrentlyDown();
                if (altEnterNow && !_wasAltEnterDown)
                {
                    _lastAltEnterRealtime = now;
                }

                _wasAltEnterDown = altEnterNow;
            }
        }

        if (_startupRestoreActive)
        {
            if (!_startupAppliedOnce && MonitorHelper.HasGameWindow())
            {
                ApplyStartupSavedState(now);
            }
            else if (_startupAppliedOnce && _startupRestoreUntil >= 0f && now > _startupRestoreUntil)
            {
                _startupRestoreActive = false;
                PersistCurrentState();
            }
        }

        if (_config.ForceBorderlessFullscreen && now <= _win32EnforceUntil && IsWin32BorderlessActive())
        {
            ApplyWin32BorderlessIfReady(logOnApply: false);
        }

        if (_activeState == ActiveDisplayState.Windowed && now <= _pendingRestoreBordersUntil)
        {
            MonitorHelper.EnsureWin32WindowedBorders();
        }

        if (_pendingDisplayVerifyTime >= 0f && now >= _pendingDisplayVerifyTime)
        {
            _pendingDisplayVerifyTime = -1f;
            _log.LogInfo($"Post-switch display state: {GetDisplayStateSummary()}");
        }

        bool recentFallbackAltEnter = shouldHookAltEnter && !MonitorHelper.IsWndProcHookInstalled && (now - _lastAltEnterRealtime <= 1.5f);
        if (recentFallbackAltEnter || now >= _nextDisplayCheckTime)
        {
            if (now >= _nextDisplayCheckTime)
            {
                _nextDisplayCheckTime = now + _config.BorderlessCheckIntervalSeconds;
            }

            EnsureBorderlessState(forceCheck: recentFallbackAltEnter);
        }

        if (now >= _nextFpsCheckTime)
        {
            _nextFpsCheckTime = now + _config.FpsCheckIntervalSeconds;
            EvaluateFpsAndVSync(forceLog: false);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_initialized && !(_startupRestoreActive && !_startupAppliedOnce))
        {
            _startupRestoreActive = false;
            PersistCurrentState();
        }

        _startupRestoreActive = false;
        MonitorHelper.UninstallAltEnterHook();
        HarmonyPatches.Uninstall();
        _hotReloader.Dispose();
        if (ReferenceEquals(Instance, this))
        {
            Instance = null;
        }
    }

    internal bool HandleSetResolutionFullScreenMode(ref int width, ref int height, ref int fullscreenModeValue)
    {
        if (_isApplyingDisplay)
        {
            return true;
        }

        if (_startupRestoreActive)
        {
            return HandleStartupSetResolutionFullScreenMode(ref width, ref height, ref fullscreenModeValue);
        }

        if (!IsFullscreenModeInt(fullscreenModeValue))
        {
            if (fullscreenModeValue == ModeWindowed)
            {
                EnterWindowedByGame(width, height);
                if (_config.VerboseLogging)
                {
                    _log.LogInfo($"Intercepted SetResolution(FullScreenMode) -> Windowed {width}x{height}");
                }
            }

            return true;
        }

        CaptureCurrentWindowedSizeIfNormal();
        _gameWantsFullscreen = true;
        if (!_config.ForceBorderlessFullscreen)
        {
            _activeState = ActiveDisplayState.Windowed;
            PersistCurrentState();
            return true;
        }

        ActiveDisplayState targetState = ResolveGameFullscreenTargetState();
        ConfigureInterceptedFullscreenResolution(targetState, ref width, ref height, ref fullscreenModeValue);
        PersistCurrentState();
        if (_config.VerboseLogging)
        {
            _log.LogInfo($"Intercepted SetResolution(FullScreenMode) -> {targetState} {width}x{height}");
        }

        return true;
    }

    internal void OnDisplaySetterCompleted()
    {
        if (_isApplyingDisplay)
        {
            return;
        }

        if (_config.ForceBorderlessFullscreen && IsWin32BorderlessActive())
        {
            ApplyWin32BorderlessIfReady(logOnApply: _config.VerboseLogging);
        }
        else if (_activeState == ActiveDisplayState.Windowed)
        {
            MonitorHelper.EnsureWin32WindowedBorders();
        }
    }

    internal bool HandleSetResolutionBool(int width, int height, bool fullscreen)
    {
        if (_isApplyingDisplay)
        {
            return true;
        }

        if (_startupRestoreActive)
        {
            ApplyStartupSavedState(SafeGetRealtimeSinceStartup());
            return false;
        }

        if (!fullscreen)
        {
            EnterWindowedByGame(width, height);
            return true;
        }

        CaptureCurrentWindowedSizeIfNormal();
        _gameWantsFullscreen = true;
        if (!_config.ForceBorderlessFullscreen)
        {
            return true;
        }

        ActiveDisplayState targetState = ResolveGameFullscreenTargetState();
        ApplyDisplayState(targetState, width, height, $"Intercepted SetResolution({width}x{height}, fullscreen=true)");
        return false;
    }

    internal bool HandleSetFullScreenMode(ref int fullscreenModeValue)
    {
        if (_isApplyingDisplay)
        {
            return true;
        }

        if (_startupRestoreActive)
        {
            ApplyStartupSavedState(SafeGetRealtimeSinceStartup());
            return false;
        }

        if (!IsFullscreenModeInt(fullscreenModeValue))
        {
            if (fullscreenModeValue == ModeWindowed)
            {
                EnterWindowedByGame(Screen.width, Screen.height);
            }

            return true;
        }

        CaptureCurrentWindowedSizeIfNormal();
        _gameWantsFullscreen = true;
        if (!_config.ForceBorderlessFullscreen)
        {
            return true;
        }

        ActiveDisplayState targetState = ResolveGameFullscreenTargetState();
        ApplyDisplayState(targetState, Screen.width, Screen.height, "Intercepted set_fullScreenMode");
        return false;
    }

    internal bool HandleSetFullScreen(bool fullscreen)
    {
        if (_isApplyingDisplay)
        {
            return true;
        }

        if (_startupRestoreActive)
        {
            ApplyStartupSavedState(SafeGetRealtimeSinceStartup());
            return false;
        }

        if (!fullscreen)
        {
            EnterWindowedByGame(Screen.width, Screen.height);
            return true;
        }

        CaptureCurrentWindowedSizeIfNormal();
        _gameWantsFullscreen = true;
        if (!_config.ForceBorderlessFullscreen)
        {
            return true;
        }

        ActiveDisplayState targetState = ResolveGameFullscreenTargetState();
        ApplyDisplayState(targetState, Screen.width, Screen.height, "Intercepted set_fullScreen(true)");
        return false;
    }

    internal void HandleGetFullScreen(ref bool result)
    {
        if (_isApplyingDisplay || _isQueryingDisplay)
        {
            return;
        }

        if (_config.ForceBorderlessFullscreen && IsWin32BorderlessActive())
        {
            result = true;
        }
    }

    internal void HandleGetFullScreenMode(ref int fullscreenModeValue)
    {
        if (_isApplyingDisplay || _isQueryingDisplay)
        {
            return;
        }

        if (_config.ForceBorderlessFullscreen && IsWin32BorderlessActive())
        {
            fullscreenModeValue = ModeFullScreenWindow;
        }
    }

    internal void HandleSetTargetFrameRate(ref int targetFrameRate)
    {
        if (_isApplyingFps)
        {
            return;
        }

        _gameRequestedTargetFrameRate = targetFrameRate;

        if (TryGetDesiredFps(out int desiredFps))
        {
            if (targetFrameRate != desiredFps && _config.VerboseLogging)
            {
                _log.LogInfo($"Intercepted Application.targetFrameRate={targetFrameRate} -> enforcing {desiredFps}");
            }

            targetFrameRate = desiredFps;
            _modOverrodeTargetFps = true;
        }
    }

    internal void HandleSetVSyncCount(ref int vSyncCount)
    {
        if (_isApplyingFps)
        {
            return;
        }

        _gameRequestedVSyncCount = vSyncCount;

        if (ShouldForceVSyncOff())
        {
            if (vSyncCount != 0 && _config.VerboseLogging)
            {
                _log.LogInfo($"Intercepted QualitySettings.vSyncCount={vSyncCount} -> enforcing 0");
            }

            vSyncCount = 0;
            _modOverrodeVSync = true;
        }
    }

    private void OnConfigReloaded()
    {
        _log.LogInfo(
            $"Applying updated config (Borderless={_config.ForceBorderlessFullscreen}, Method={_config.BorderlessMethod}, " +
            $"AltEnterCycle={_config.EnableAltEnterCycle}, NativeRes={_config.ForceNativeResolution}, " +
            $"FgFPS={_config.ForegroundTargetFps}, BgFPS={_config.BackgroundTargetFps}, VSync={_config.VSyncPolicy}).");

        MonitorHelper.SyncAltEnterHook(_config.ForceBorderlessFullscreen && _config.EnableAltEnterCycle);
        EvaluateFpsAndVSync(forceLog: true);

        bool borderlessToggleChanged = _config.ForceBorderlessFullscreen != _lastAppliedForceBorderless;
        bool methodChanged = _config.BorderlessMethod != _lastAppliedBorderlessMethod;
        bool nativeResChanged = _config.ForceNativeResolution != _lastAppliedForceNativeResolution;

        _lastAppliedForceBorderless = _config.ForceBorderlessFullscreen;
        _lastAppliedBorderlessMethod = _config.BorderlessMethod;
        _lastAppliedForceNativeResolution = _config.ForceNativeResolution;

        if (!_config.ForceBorderlessFullscreen)
        {
            _startupRestoreActive = false;
            if (borderlessToggleChanged && _gameWantsFullscreen)
            {
                RestoreUnityFullScreenWindow();
            }

            return;
        }

        if ((borderlessToggleChanged || methodChanged) && _gameWantsFullscreen)
        {
            _startupRestoreActive = false;
            ApplyDisplayState(GetDefaultFullscreenState(), Screen.width, Screen.height, "Config reloaded (display mode updated)");
            return;
        }

        if (nativeResChanged && _activeState != ActiveDisplayState.Windowed)
        {
            _startupRestoreActive = false;
            ApplyDisplayState(_activeState, Screen.width, Screen.height, "Config reloaded (resolution preference updated)");
        }
    }

    private void AdvanceAltEnterCycle()
    {
        if (!_config.ForceBorderlessFullscreen)
        {
            return;
        }

        _startupRestoreActive = false;

        ActiveDisplayState nextState = _activeState switch
        {
            ActiveDisplayState.BorderlessFullscreen => ActiveDisplayState.Windowed,
            ActiveDisplayState.Windowed => ActiveDisplayState.BorderlessMaximized,
            ActiveDisplayState.BorderlessMaximized => ActiveDisplayState.BorderlessFullscreen,
            _ => ActiveDisplayState.BorderlessFullscreen
        };

        ApplyDisplayState(nextState, Screen.width, Screen.height, $"Alt+Enter cycle ({_activeState} -> {nextState})");
    }

    private void EnterWindowedByGame(int width, int height)
    {
        _activeState = ActiveDisplayState.Windowed;
        _gameWantsFullscreen = false;
        _win32EnforceUntil = -1f;
        _pendingRestoreBordersUntil = SafeGetRealtimeSinceStartup() + 0.8f;

        if (IsReasonableWindowedSize(width, height))
        {
            _lastNormalWindowWidth = width;
            _lastNormalWindowHeight = height;
        }

        MonitorHelper.EnsureWin32WindowedBorders();
        PersistCurrentState();
    }

    private void EnsureBorderlessState(bool forceCheck)
    {
        if (_startupRestoreActive && !_startupAppliedOnce)
        {
            return;
        }

        if (!_config.ForceBorderlessFullscreen)
        {
            return;
        }

        if (!forceCheck && SafeGetRealtimeSinceStartup() < _displayCooldownUntil)
        {
            return;
        }

        try
        {
            EnsureBorderlessStateInternal();
        }
        catch (Exception ex)
        {
            if (_config.VerboseLogging)
            {
                _log.LogWarning($"Borderless check failed: {ex.Message}");
            }
        }
    }

    private void EnsureBorderlessStateInternal()
    {
#if LEGACY_UNITY
        EnsureLegacyBorderlessState();
#else
        if (HasFullScreenMode)
        {
            EnsureBorderlessModernUnity();
            return;
        }

        EnsureLegacyBorderlessState();
#endif
    }

    private void EnsureLegacyBorderlessState()
    {
        if (SafeGetRealFullScreen())
        {
            if (_activeState != ActiveDisplayState.Windowed && IsRecentAltEnter())
            {
                _lastAltEnterRealtime = -10f;
                AdvanceAltEnterCycle();
                return;
            }

            _lastAltEnterRealtime = -10f;
            ActiveDisplayState targetState = _activeState != ActiveDisplayState.Windowed ? _activeState : GetDefaultFullscreenState();
            ApplyDisplayState(targetState, Screen.width, Screen.height, "State check detected legacy fullscreen");
            return;
        }

        if (_activeState == ActiveDisplayState.BorderlessMaximized)
        {
            if (MonitorHelper.TryGetWorkAreaBounds(out _, out _, out int workW, out int workH) &&
                (workW != _targetBorderlessWidth || workH != _targetBorderlessHeight))
            {
                ApplyDisplayState(ActiveDisplayState.BorderlessMaximized, workW, workH, "Work area changed (taskbar moved/resized)");
                return;
            }

            ApplyWin32BorderlessIfReady(logOnApply: _config.VerboseLogging);
            return;
        }

        if (_activeState == ActiveDisplayState.BorderlessFullscreen)
        {
            if (_config.ForceNativeResolution &&
                MonitorHelper.TryGetNativeMonitorResolution(out int nativeW, out int nativeH) &&
                (nativeW != _targetBorderlessWidth || nativeH != _targetBorderlessHeight))
            {
                ApplyDisplayState(ActiveDisplayState.BorderlessFullscreen, nativeW, nativeH, "Monitor resolution changed");
                return;
            }

            ApplyWin32BorderlessIfReady(logOnApply: _config.VerboseLogging);
            return;
        }

        CaptureCurrentWindowedSizeIfNormal();
    }

#if !LEGACY_UNITY
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EnsureBorderlessModernUnity()
    {
        FullScreenMode mode = SafeGetRealFullScreenMode();
        bool unityIsFullscreen = mode == FullScreenMode.ExclusiveFullScreen || mode == FullScreenMode.FullScreenWindow;

        if (_activeState == ActiveDisplayState.BorderlessFullscreen && _config.BorderlessMethod == BorderlessMode.UnityFullScreenWindow)
        {
            if (mode == FullScreenMode.ExclusiveFullScreen)
            {
                ApplyDisplayState(ActiveDisplayState.BorderlessFullscreen, Screen.width, Screen.height, "State check detected ExclusiveFullScreen");
            }
            else if (mode == FullScreenMode.FullScreenWindow && _config.ForceNativeResolution)
            {
                if (MonitorHelper.TryGetNativeMonitorResolution(out int nativeW, out int nativeH) &&
                    (Screen.width != nativeW || Screen.height != nativeH))
                {
                    ApplyDisplayState(ActiveDisplayState.BorderlessFullscreen, nativeW, nativeH, "Upgrading FullScreenWindow to native resolution");
                }
            }
            else if (mode == FullScreenMode.Windowed)
            {
                _activeState = ActiveDisplayState.Windowed;
                _gameWantsFullscreen = false;
                PersistCurrentState();
            }

            return;
        }

        if (unityIsFullscreen)
        {
            if (_startupRestoreActive && _startupTargetState == ActiveDisplayState.Windowed)
            {
                ApplyDisplayState(
                    ActiveDisplayState.Windowed,
                    _startupSavedWindowedWidth,
                    _startupSavedWindowedHeight,
                    "Enforcing saved Windowed state during startup");
                return;
            }

            if (_activeState != ActiveDisplayState.Windowed && IsRecentAltEnter())
            {
                _lastAltEnterRealtime = -10f;
                AdvanceAltEnterCycle();
                return;
            }

            _lastAltEnterRealtime = -10f;
            ActiveDisplayState targetState = _activeState != ActiveDisplayState.Windowed ? _activeState : GetDefaultFullscreenState();
            ApplyDisplayState(targetState, Screen.width, Screen.height, $"State check detected {mode}");
            return;
        }

        // Unity is currently in FullScreenMode.Windowed
        if (_activeState == ActiveDisplayState.BorderlessMaximized)
        {
            if (MonitorHelper.TryGetWorkAreaBounds(out _, out _, out int workW, out int workH) &&
                (workW != _targetBorderlessWidth || workH != _targetBorderlessHeight))
            {
                ApplyDisplayState(ActiveDisplayState.BorderlessMaximized, workW, workH, "Work area changed (taskbar moved/resized)");
                return;
            }

            ApplyWin32BorderlessIfReady(logOnApply: _config.VerboseLogging);
            return;
        }

        if (_activeState == ActiveDisplayState.BorderlessFullscreen)
        {
            if (_config.ForceNativeResolution &&
                MonitorHelper.TryGetNativeMonitorResolution(out int nativeW, out int nativeH) &&
                (nativeW != _targetBorderlessWidth || nativeH != _targetBorderlessHeight))
            {
                ApplyDisplayState(ActiveDisplayState.BorderlessFullscreen, nativeW, nativeH, "Monitor resolution changed");
                return;
            }

            ApplyWin32BorderlessIfReady(logOnApply: _config.VerboseLogging);
            return;
        }

        CaptureCurrentWindowedSizeIfNormal();
    }
#endif

    private void ApplyDisplayState(ActiveDisplayState targetState, int requestedWidth, int requestedHeight, string reason)
    {
        if (targetState == ActiveDisplayState.Windowed)
        {
            _activeState = ActiveDisplayState.Windowed;
            _gameWantsFullscreen = false;
            _win32EnforceUntil = -1f;

            ResolveWindowedSize(requestedWidth, requestedHeight, out int winW, out int winH);

            _isApplyingDisplay = true;
            try
            {
                float now = SafeGetRealtimeSinceStartup();
                SetUnityWindowedResolution(winW, winH);
                _pendingRestoreBordersUntil = now + 1.0f;
                _displayCooldownUntil = now + Math.Max(0.5f, _config.BorderlessCheckIntervalSeconds);
                _pendingDisplayVerifyTime = now + 0.45f;
                MonitorHelper.EnsureWin32WindowedBorders();
                _log.LogInfo($"{reason} -> Windowed ({winW}x{winH})");
            }
            finally
            {
                _isApplyingDisplay = false;
            }

            PersistCurrentState();
            return;
        }

        if (_activeState == ActiveDisplayState.Windowed)
        {
            CaptureCurrentWindowedSizeIfNormal();
        }

        ResolveStateResolution(targetState, requestedWidth, requestedHeight, out int targetW, out int targetH);
        if (targetW <= 0 || targetH <= 0)
        {
            return;
        }

        _activeState = targetState;
        _gameWantsFullscreen = true;
        _targetBorderlessWidth = targetW;
        _targetBorderlessHeight = targetH;

        _isApplyingDisplay = true;
        try
        {
            float now = SafeGetRealtimeSinceStartup();

#if !LEGACY_UNITY
            if (targetState == ActiveDisplayState.BorderlessFullscreen &&
                _config.BorderlessMethod == BorderlessMode.UnityFullScreenWindow &&
                HasFullScreenMode)
            {
                SetUnityFullScreenWindowResolution(targetW, targetH);
                _win32EnforceUntil = -1f;
                _log.LogInfo($"{reason} -> FullScreenWindow ({targetW}x{targetH})");
            }
            else
#endif
            {
                bool useWorkArea = targetState == ActiveDisplayState.BorderlessMaximized;
                bool matchBoundsOrigin = useWorkArea || _config.ForceNativeResolution;

                SetUnityWindowedResolution(targetW, targetH);
                _win32EnforceUntil = now + 1.0f;
                _pendingRestoreBordersUntil = -1f;
                MonitorHelper.EnsureWin32BorderlessWindow(targetW, targetH, useWorkArea, matchBoundsOrigin);
                _log.LogInfo($"{reason} -> {targetState} ({targetW}x{targetH})");
            }

            _displayCooldownUntil = now + Math.Max(0.5f, _config.BorderlessCheckIntervalSeconds);
            _pendingDisplayVerifyTime = now + 0.45f;
        }
        finally
        {
            _isApplyingDisplay = false;
        }

        PersistCurrentState();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RestoreUnityFullScreenWindow()
    {
        _isApplyingDisplay = true;
        try
        {
            ResolveStateResolution(ActiveDisplayState.BorderlessFullscreen, Screen.width, Screen.height, out int targetW, out int targetH);
#if LEGACY_UNITY
            Screen.SetResolution(targetW, targetH, true);
#else
            SetUnityFullScreenWindowResolution(targetW, targetH);
#endif
            _win32EnforceUntil = -1f;
            _activeState = ActiveDisplayState.Windowed;
            _pendingDisplayVerifyTime = SafeGetRealtimeSinceStartup() + 0.45f;
            _log.LogInfo($"ForceBorderlessFullscreen disabled -> restored native fullscreen ({targetW}x{targetH})");
        }
        finally
        {
            _isApplyingDisplay = false;
        }

        PersistCurrentState();
    }

    private void ApplyWin32BorderlessIfReady(bool logOnApply)
    {
        if (!IsWin32BorderlessActive())
        {
            return;
        }

        bool useWorkArea = _activeState == ActiveDisplayState.BorderlessMaximized;
        bool matchBoundsOrigin = useWorkArea || _config.ForceNativeResolution;

        if (_targetBorderlessWidth <= 0 || _targetBorderlessHeight <= 0)
        {
            ResolveStateResolution(_activeState, Screen.width, Screen.height, out _targetBorderlessWidth, out _targetBorderlessHeight);
        }

        bool changed = MonitorHelper.EnsureWin32BorderlessWindow(
            _targetBorderlessWidth,
            _targetBorderlessHeight,
            useWorkArea,
            matchBoundsOrigin);

        if (changed && logOnApply)
        {
            _log.LogInfo($"Applied {_activeState} style ({_targetBorderlessWidth}x{_targetBorderlessHeight}): {MonitorHelper.GetWindowDiagnostics()}");
        }
    }

    private ActiveDisplayState GetDefaultFullscreenState()
    {
        return _config.BorderlessMethod == BorderlessMode.Win32BorderlessMaximized
            ? ActiveDisplayState.BorderlessMaximized
            : ActiveDisplayState.BorderlessFullscreen;
    }

    private ActiveDisplayState ResolveGameFullscreenTargetState()
    {
        return _activeState == ActiveDisplayState.BorderlessMaximized
            ? ActiveDisplayState.BorderlessMaximized
            : GetDefaultFullscreenState();
    }

    private bool IsWin32BorderlessActive()
    {
        return _activeState == ActiveDisplayState.BorderlessMaximized ||
               (_activeState == ActiveDisplayState.BorderlessFullscreen && _config.BorderlessMethod != BorderlessMode.UnityFullScreenWindow);
    }

    private void ResolveStateResolution(ActiveDisplayState state, int requestedWidth, int requestedHeight, out int width, out int height)
    {
        if (state == ActiveDisplayState.BorderlessMaximized)
        {
            if (MonitorHelper.TryGetWorkAreaBounds(out _, out _, out int workW, out int workH))
            {
                width = workW;
                height = workH;
                return;
            }
        }

        if (_config.ForceNativeResolution && MonitorHelper.TryGetNativeMonitorResolution(out int nativeW, out int nativeH))
        {
            width = nativeW;
            height = nativeH;
            return;
        }

        width = requestedWidth > 0 ? requestedWidth : Screen.width;
        height = requestedHeight > 0 ? requestedHeight : Screen.height;
    }

    private void CaptureCurrentWindowedSizeIfNormal(bool allowDuringStartupRestore = false)
    {
        if (_startupRestoreActive && !allowDuringStartupRestore)
        {
            return;
        }

        if (_activeState != ActiveDisplayState.Windowed || SafeGetRealFullScreen())
        {
            return;
        }

        try
        {
            int w = Screen.width;
            int h = Screen.height;
            if (IsReasonableWindowedSize(w, h) && (w != _lastNormalWindowWidth || h != _lastNormalWindowHeight))
            {
                _lastNormalWindowWidth = w;
                _lastNormalWindowHeight = h;
                PersistCurrentState();
            }
        }
        catch
        {
            // Ignore.
        }
    }

    private void ApplyStartupSavedState(float now)
    {
        _startupAppliedOnce = true;
        if (_startupRestoreUntil < 0f)
        {
            _startupRestoreUntil = now + StartupRestoreGraceSeconds;
        }

        if (_startupTargetState == ActiveDisplayState.Windowed)
        {
            bool hasSavedSize = IsReasonableWindowedSize(_startupSavedWindowedWidth, _startupSavedWindowedHeight);
            bool alreadyWindowed = !SafeGetRealFullScreen() &&
                                   (!hasSavedSize || (Screen.width == _startupSavedWindowedWidth && Screen.height == _startupSavedWindowedHeight));
            if (alreadyWindowed)
            {
                _activeState = ActiveDisplayState.Windowed;
                _gameWantsFullscreen = false;
                _win32EnforceUntil = -1f;
                _pendingRestoreBordersUntil = now + 0.8f;
                MonitorHelper.EnsureWin32WindowedBorders();
                _log.LogInfo($"Restored saved display state -> Windowed ({Screen.width}x{Screen.height})");
                return;
            }

            ApplyDisplayState(
                ActiveDisplayState.Windowed,
                _startupSavedWindowedWidth,
                _startupSavedWindowedHeight,
                "Restoring saved display state");
            return;
        }

        if (!_config.ForceBorderlessFullscreen)
        {
            _startupRestoreActive = false;
            return;
        }

        ApplyDisplayState(
            _startupTargetState,
            Screen.width,
            Screen.height,
            $"Restoring saved display state ({_startupTargetState})");
    }

    private bool HandleStartupSetResolutionFullScreenMode(ref int width, ref int height, ref int fullscreenModeValue)
    {
        float now = SafeGetRealtimeSinceStartup();
        _startupAppliedOnce = true;
        if (_startupRestoreUntil < 0f)
        {
            _startupRestoreUntil = now + StartupRestoreGraceSeconds;
        }

        if (_startupTargetState == ActiveDisplayState.Windowed || !_config.ForceBorderlessFullscreen)
        {
            if (_startupTargetState == ActiveDisplayState.Windowed)
            {
                fullscreenModeValue = ModeWindowed;
                if (IsReasonableWindowedSize(_startupSavedWindowedWidth, _startupSavedWindowedHeight))
                {
                    width = _startupSavedWindowedWidth;
                    height = _startupSavedWindowedHeight;
                }

                _activeState = ActiveDisplayState.Windowed;
                _gameWantsFullscreen = false;
                _win32EnforceUntil = -1f;
                _pendingRestoreBordersUntil = now + 0.8f;
                _displayCooldownUntil = now + Math.Max(0.5f, _config.BorderlessCheckIntervalSeconds);
                _pendingDisplayVerifyTime = now + 0.45f;
                _log.LogInfo($"Startup restore enforced Windowed ({width}x{height})");
            }

            return true;
        }

        _gameWantsFullscreen = true;
        ConfigureInterceptedFullscreenResolution(_startupTargetState, ref width, ref height, ref fullscreenModeValue);
        _log.LogInfo($"Startup restore enforced {_startupTargetState} ({width}x{height})");
        return true;
    }

    private void ConfigureInterceptedFullscreenResolution(ActiveDisplayState targetState, ref int width, ref int height, ref int fullscreenModeValue)
    {
        ResolveStateResolution(targetState, width, height, out int targetW, out int targetH);
        width = targetW;
        height = targetH;
        _targetBorderlessWidth = targetW;
        _targetBorderlessHeight = targetH;
        _activeState = targetState;

        float now = SafeGetRealtimeSinceStartup();
        if (targetState == ActiveDisplayState.BorderlessFullscreen && _config.BorderlessMethod == BorderlessMode.UnityFullScreenWindow)
        {
            fullscreenModeValue = ModeFullScreenWindow;
            _win32EnforceUntil = -1f;
        }
        else
        {
            fullscreenModeValue = ModeWindowed;
            _win32EnforceUntil = now + 1.0f;
            _pendingRestoreBordersUntil = -1f;
        }

        _displayCooldownUntil = now + Math.Max(0.5f, _config.BorderlessCheckIntervalSeconds);
        _pendingDisplayVerifyTime = now + 0.45f;
    }

    private void PersistCurrentState()
    {
        if (!_config.RememberDisplayState || _startupRestoreActive)
        {
            return;
        }

        _stateStore.SaveIfChanged(_activeState, _lastNormalWindowWidth, _lastNormalWindowHeight);
    }

    private static bool IsReasonableWindowedSize(int width, int height)
    {
        if (width < 400 || height < 300)
        {
            return false;
        }

        if (MonitorHelper.TryGetWorkAreaSize(out int workW, out int workH))
        {
            return width <= workW - 32 && height <= workH - 48;
        }

        return true;
    }

    private void ResolveWindowedSize(int requestedWidth, int requestedHeight, out int width, out int height)
    {
        if (_activeState == ActiveDisplayState.Windowed && IsReasonableWindowedSize(requestedWidth, requestedHeight))
        {
            width = requestedWidth;
            height = requestedHeight;
            return;
        }

        if (IsReasonableWindowedSize(_lastNormalWindowWidth, _lastNormalWindowHeight))
        {
            width = _lastNormalWindowWidth;
            height = _lastNormalWindowHeight;
            return;
        }

        if (MonitorHelper.TryGetWorkAreaSize(out int workW, out int workH))
        {
            width = Math.Max(800, (workW * 4) / 5);
            height = Math.Max(600, (workH * 4) / 5);
            return;
        }

        width = 1280;
        height = 720;
    }

    private bool IsRecentAltEnter()
    {
        return SafeGetRealtimeSinceStartup() - _lastAltEnterRealtime <= 1.5f;
    }

    private void SetUnityWindowedResolution(int width, int height)
    {
#if LEGACY_UNITY
        Screen.SetResolution(width, height, false);
#else
        if (HasSetResolutionFullScreenMode)
        {
            SetUnityWindowedModern(width, height);
        }
        else
        {
            Screen.SetResolution(width, height, false);
        }
#endif
    }

#if !LEGACY_UNITY
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SetUnityWindowedModern(int width, int height)
    {
        Screen.SetResolution(width, height, FullScreenMode.Windowed);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SetUnityFullScreenWindowResolution(int width, int height)
    {
        Screen.SetResolution(width, height, FullScreenMode.FullScreenWindow);
    }
#endif

    private static bool IsFullscreenModeInt(int mode)
    {
        return mode == ModeExclusiveFullScreen || mode == ModeFullScreenWindow;
    }

    private void EvaluateFpsAndVSync(bool forceLog)
    {
        _isApplyingFps = true;
        try
        {
            bool hasDesiredFps = TryGetDesiredFps(out int desiredFps);
            int currentTargetFps = SafeGetTargetFrameRate();
            int currentVSync = SafeGetVSyncCount();

            if (hasDesiredFps)
            {
                ApplyManagedFps(desiredFps, currentTargetFps, forceLog);
                ApplyManagedVSync(currentVSync, forceLog);
            }
            else
            {
                RestoreOrSyncTargetFps(currentTargetFps, forceLog);
                RestoreOrSyncVSync(currentVSync, forceLog);
            }
        }
        catch (Exception ex)
        {
            if (_config.VerboseLogging)
            {
                _log.LogWarning($"FPS/VSync evaluation failed: {ex.Message}");
            }
        }
        finally
        {
            _isApplyingFps = false;
        }
    }

    private void ApplyManagedFps(int desiredFps, int currentTargetFps, bool forceLog)
    {
        if (currentTargetFps != desiredFps)
        {
            Application.targetFrameRate = desiredFps;
            if (forceLog || _config.VerboseLogging)
            {
                _log.LogInfo($"Set targetFrameRate = {desiredFps} ({(_lastFocused ? "Foreground" : "Background")})");
            }
        }

        _modOverrodeTargetFps = true;
    }

    private void ApplyManagedVSync(int currentVSync, bool forceLog)
    {
        if (_config.VSyncPolicy == VSyncOverrideMode.KeepGameSetting)
        {
            _modOverrodeVSync = false;
            return;
        }

        if (currentVSync != 0)
        {
            QualitySettings.vSyncCount = 0;
            if (forceLog || _config.VerboseLogging)
            {
                _log.LogInfo($"Set vSyncCount = 0 (saved game vSyncCount={_gameRequestedVSyncCount})");
            }
        }

        _modOverrodeVSync = true;
    }

    private void RestoreOrSyncTargetFps(int currentTargetFps, bool forceLog)
    {
        if (_modOverrodeTargetFps)
        {
            if (currentTargetFps != _gameRequestedTargetFrameRate)
            {
                Application.targetFrameRate = _gameRequestedTargetFrameRate;
                if (forceLog || _config.VerboseLogging)
                {
                    _log.LogInfo($"Restored game targetFrameRate = {_gameRequestedTargetFrameRate}");
                }
            }

            _modOverrodeTargetFps = false;
        }
        else
        {
            _gameRequestedTargetFrameRate = currentTargetFps;
        }
    }

    private void RestoreOrSyncVSync(int currentVSync, bool forceLog)
    {
        if (_config.VSyncPolicy == VSyncOverrideMode.ForceOff)
        {
            if (currentVSync != 0)
            {
                QualitySettings.vSyncCount = 0;
                if (forceLog || _config.VerboseLogging)
                {
                    _log.LogInfo("Forced vSyncCount = 0 (VSyncPolicy=ForceOff)");
                }
            }

            _modOverrodeVSync = true;
            return;
        }

        if (_config.VSyncPolicy == VSyncOverrideMode.Auto && _modOverrodeVSync)
        {
            if (currentVSync != _gameRequestedVSyncCount)
            {
                QualitySettings.vSyncCount = _gameRequestedVSyncCount;
                if (forceLog || _config.VerboseLogging)
                {
                    _log.LogInfo($"Restored game vSyncCount = {_gameRequestedVSyncCount}");
                }
            }

            _modOverrodeVSync = false;
            return;
        }

        _modOverrodeVSync = false;
        _gameRequestedVSyncCount = currentVSync;
    }

    private bool TryGetDesiredFps(out int desiredFps)
    {
        desiredFps = _lastFocused ? _config.ForegroundTargetFps : _config.BackgroundTargetFps;
        return desiredFps >= 0;
    }

    private bool ShouldForceVSyncOff()
    {
        if (_config.VSyncPolicy == VSyncOverrideMode.ForceOff)
        {
            return true;
        }

        return _config.VSyncPolicy == VSyncOverrideMode.Auto && TryGetDesiredFps(out _);
    }

    private bool SafeGetRealFullScreen()
    {
        _isQueryingDisplay = true;
        try
        {
            return Screen.fullScreen;
        }
        catch
        {
            return false;
        }
        finally
        {
            _isQueryingDisplay = false;
        }
    }

#if !LEGACY_UNITY
    [MethodImpl(MethodImplOptions.NoInlining)]
    private FullScreenMode SafeGetRealFullScreenMode()
    {
        _isQueryingDisplay = true;
        try
        {
            return Screen.fullScreenMode;
        }
        finally
        {
            _isQueryingDisplay = false;
        }
    }
#endif

    private string GetDisplayStateSummary()
    {
        string modeText = "n/a";
#if !LEGACY_UNITY
        if (HasFullScreenMode)
        {
            try
            {
                modeText = SafeGetRealFullScreenMode().ToString();
            }
            catch
            {
                modeText = "err";
            }
        }
#endif

        string unityText;
        try
        {
            unityText = $"state={_activeState}, mode={modeText}, fullScreen={SafeGetRealFullScreen()}, res={Screen.width}x{Screen.height}";
        }
        catch (Exception ex)
        {
            unityText = $"unityErr={ex.Message}";
        }

        return $"{unityText}, {MonitorHelper.GetWindowDiagnostics()}";
    }

    private static bool ResolveFullScreenModeAvailable()
    {
        try
        {
            return typeof(Screen).GetProperty("fullScreenMode", BindingFlags.Public | BindingFlags.Static) != null;
        }
        catch
        {
            return false;
        }
    }

    private static bool ResolveSetResolutionFullScreenModeAvailable()
    {
        try
        {
            foreach (MethodInfo method in typeof(Screen).GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (method.Name != "SetResolution")
                {
                    continue;
                }

                ParameterInfo[] parameters = method.GetParameters();
                if (parameters.Length >= 3 &&
                    parameters[0].ParameterType == typeof(int) &&
                    parameters[1].ParameterType == typeof(int) &&
                    parameters[2].ParameterType.FullName == "UnityEngine.FullScreenMode")
                {
                    return true;
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool SafeGetIsFocused()
    {
        try
        {
            return Application.isFocused;
        }
        catch
        {
            return true;
        }
    }

    private static int SafeGetTargetFrameRate()
    {
        try
        {
            return Application.targetFrameRate;
        }
        catch
        {
            return -1;
        }
    }

    private static int SafeGetVSyncCount()
    {
        try
        {
            return QualitySettings.vSyncCount;
        }
        catch
        {
            return 0;
        }
    }

    private static float SafeGetRealtimeSinceStartup()
    {
        try
        {
            return Time.realtimeSinceStartup;
        }
        catch
        {
            return Environment.TickCount / 1000f;
        }
    }
}
