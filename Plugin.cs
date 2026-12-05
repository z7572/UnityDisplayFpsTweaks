using System;
using BepInEx;
using UnityEngine;

#if BEPINEX6_IL2CPP
using BepInEx.Unity.IL2CPP;
#endif

namespace UnityDisplayFpsTweaks;

#if BEPINEX6_IL2CPP
[BepInPlugin(PluginInfo.Guid, PluginInfo.Name, PluginInfo.Version)]
public sealed class Plugin : BasePlugin
{
    private DisplayAndFpsController _controller;

    public override void Load()
    {
        var config = new ModConfig(Config);
        _controller = new DisplayAndFpsController(config, Log);
        _controller.Initialize();

        TweaksRunner.Controller = _controller;
        AddComponent<TweaksRunner>();
    }

    public override bool Unload()
    {
        HarmonyPatches.Uninstall();
        _controller?.Dispose();
        _controller = null;
        TweaksRunner.Controller = null;
        return base.Unload();
    }
}

internal sealed class TweaksRunner : MonoBehaviour
{
    internal static DisplayAndFpsController Controller;

    public TweaksRunner(IntPtr ptr) : base(ptr) { }

    private void Update()
    {
        Controller?.Tick();
    }

    private void OnDestroy()
    {
        Controller?.Dispose();
    }
}
#elif BEPINEX5_MONO
[BepInPlugin(PluginInfo.Guid, PluginInfo.Name, PluginInfo.Version)]
public sealed class Plugin : BaseUnityPlugin
{
    private DisplayAndFpsController _controller;

    private void Awake()
    {
        var config = new ModConfig(Config);
        _controller = new DisplayAndFpsController(config, Logger);
        _controller.Initialize();
    }

    private void Update()
    {
        _controller?.Tick();
    }

    private void OnDestroy()
    {
        HarmonyPatches.Uninstall();
        _controller?.Dispose();
        _controller = null;
    }
}
#endif
