using System;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace UnityDisplayFpsTweaks;

/// <summary>
/// Dynamically discovers and patches Unity display and frame-rate APIs so the plugin
/// remains resilient across Unity versions and stripped IL2CPP builds.
/// </summary>
internal static class HarmonyPatches
{
    private static Harmony _harmony;

    public static void Install(ManualLogSource log)
    {
        if (_harmony != null)
        {
            return;
        }

        _harmony = new Harmony(PluginInfo.Guid);

        PatchSetResolution(log);
        PatchStaticPropertySetter(
            log,
            typeof(Screen),
            "fullScreenMode",
            typeof(FullScreenModeHooks).GetMethod(nameof(FullScreenModeHooks.SetFullScreenModePrefix), BindingFlags.Static | BindingFlags.NonPublic));
        PatchStaticPropertySetter(
            log,
            typeof(Screen),
            "fullScreen",
            typeof(HarmonyPatches).GetMethod(nameof(SetFullScreenPrefix), BindingFlags.Static | BindingFlags.NonPublic));
        PatchStaticPropertyGetter(
            log,
            typeof(Screen),
            "fullScreenMode",
            typeof(FullScreenModeHooks).GetMethod(nameof(FullScreenModeHooks.GetFullScreenModePostfix), BindingFlags.Static | BindingFlags.NonPublic));
        PatchStaticPropertyGetter(
            log,
            typeof(Screen),
            "fullScreen",
            typeof(HarmonyPatches).GetMethod(nameof(GetFullScreenPostfix), BindingFlags.Static | BindingFlags.NonPublic));
        PatchStaticPropertySetter(
            log,
            typeof(Application),
            "targetFrameRate",
            typeof(HarmonyPatches).GetMethod(nameof(SetTargetFrameRatePrefix), BindingFlags.Static | BindingFlags.NonPublic));
        PatchStaticPropertySetter(
            log,
            typeof(QualitySettings),
            "vSyncCount",
            typeof(HarmonyPatches).GetMethod(nameof(SetVSyncCountPrefix), BindingFlags.Static | BindingFlags.NonPublic));
    }

    public static void Uninstall()
    {
        if (_harmony == null)
        {
            return;
        }

        try
        {
            _harmony.UnpatchSelf();
        }
        catch
        {
            // Ignore unpatch errors on shutdown.
        }
        finally
        {
            _harmony = null;
        }
    }

    private static void PatchSetResolution(ManualLogSource log)
    {
        MethodInfo[] methods;
        try
        {
            methods = typeof(Screen).GetMethods(BindingFlags.Public | BindingFlags.Static);
        }
        catch (Exception ex)
        {
            log.LogWarning($"Unable to inspect Screen.SetResolution overloads: {ex.Message}");
            return;
        }

        MethodInfo boolPrefix = typeof(HarmonyPatches).GetMethod(nameof(SetResolutionBoolPrefix), BindingFlags.Static | BindingFlags.NonPublic);
        MethodInfo modePrefix = null;

        int patchedCount = 0;
        foreach (MethodInfo method in methods)
        {
            if (method.Name != "SetResolution")
            {
                continue;
            }

            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length < 3 ||
                parameters[0].ParameterType != typeof(int) ||
                parameters[1].ParameterType != typeof(int))
            {
                continue;
            }

            Type modeParamType = parameters[2].ParameterType;
            if (modeParamType == typeof(bool))
            {
                if (TryPatchPrefix(log, method, boolPrefix))
                {
                    patchedCount++;
                }
            }
            else if (modeParamType.FullName == "UnityEngine.FullScreenMode")
            {
                modePrefix ??= typeof(FullScreenModeHooks).GetMethod(
                    nameof(FullScreenModeHooks.SetResolutionFullScreenModePrefix),
                    BindingFlags.Static | BindingFlags.NonPublic);

                if (TryPatchPrefix(log, method, modePrefix))
                {
                    patchedCount++;
                }
            }
        }

        if (patchedCount == 0)
        {
            log.LogWarning("No Screen.SetResolution overloads could be patched; relying on fallback state checks.");
        }
    }

    private static void PatchStaticPropertySetter(ManualLogSource log, Type targetType, string propertyName, MethodInfo prefix)
    {
        if (prefix == null)
        {
            return;
        }

        try
        {
            PropertyInfo prop = targetType.GetProperty(propertyName, BindingFlags.Public | BindingFlags.Static);
            MethodInfo setter = prop?.GetSetMethod(true);
            if (setter == null)
            {
                return;
            }

            TryPatchPrefix(log, setter, prefix);
        }
        catch (Exception ex)
        {
            log.LogWarning($"Could not inspect {targetType.Name}.{propertyName} setter: {ex.Message}");
        }
    }

    private static void PatchStaticPropertyGetter(ManualLogSource log, Type targetType, string propertyName, MethodInfo postfix)
    {
        if (postfix == null)
        {
            return;
        }

        try
        {
            PropertyInfo prop = targetType.GetProperty(propertyName, BindingFlags.Public | BindingFlags.Static);
            MethodInfo getter = prop?.GetGetMethod(true);
            if (getter == null)
            {
                return;
            }

            TryPatchPostfix(log, getter, postfix);
        }
        catch (Exception ex)
        {
            log.LogWarning($"Could not inspect {targetType.Name}.{propertyName} getter: {ex.Message}");
        }
    }

    private static bool TryPatchPrefix(ManualLogSource log, MethodBase original, MethodInfo prefix)
    {
        try
        {
            _harmony.Patch(original, prefix: new HarmonyMethod(prefix));
            return true;
        }
        catch (Exception ex)
        {
            log.LogWarning($"Harmony prefix skipped for {original.DeclaringType?.Name}.{original.Name}: {ex.Message}");
            return false;
        }
    }

    private static bool TryPatchPostfix(ManualLogSource log, MethodBase original, MethodInfo postfix)
    {
        try
        {
            _harmony.Patch(original, postfix: new HarmonyMethod(postfix));
            return true;
        }
        catch (Exception ex)
        {
            log.LogWarning($"Harmony postfix skipped for {original.DeclaringType?.Name}.{original.Name}: {ex.Message}");
            return false;
        }
    }

    private static bool SetResolutionBoolPrefix(int __0, int __1, bool __2)
    {
        DisplayAndFpsController controller = DisplayAndFpsController.Instance;
        return controller == null || controller.HandleSetResolutionBool(__0, __1, __2);
    }

    private static bool SetFullScreenPrefix(bool __0)
    {
        DisplayAndFpsController controller = DisplayAndFpsController.Instance;
        return controller == null || controller.HandleSetFullScreen(__0);
    }

    private static void GetFullScreenPostfix(ref bool __result)
    {
        DisplayAndFpsController.Instance?.HandleGetFullScreen(ref __result);
    }

    private static void SetTargetFrameRatePrefix(ref int __0)
    {
        DisplayAndFpsController.Instance?.HandleSetTargetFrameRate(ref __0);
    }

    private static void SetVSyncCountPrefix(ref int __0)
    {
        DisplayAndFpsController.Instance?.HandleSetVSyncCount(ref __0);
    }

    /// <summary>
    /// Isolated in a nested type so Unity 5.x/2017 Mono runtimes without UnityEngine.FullScreenMode
    /// never JIT-load the enum unless a matching overload exists.
    /// </summary>
    private static class FullScreenModeHooks
    {
        internal static bool SetResolutionFullScreenModePrefix(ref int __0, ref int __1, ref FullScreenMode __2)
        {
            DisplayAndFpsController controller = DisplayAndFpsController.Instance;
            if (controller == null)
            {
                return true;
            }

            int mode = (int)__2;
            bool shouldRunOriginal = controller.HandleSetResolutionFullScreenMode(ref __0, ref __1, ref mode);
            __2 = (FullScreenMode)mode;
            return shouldRunOriginal;
        }

        internal static bool SetFullScreenModePrefix(ref FullScreenMode __0)
        {
            DisplayAndFpsController controller = DisplayAndFpsController.Instance;
            if (controller == null)
            {
                return true;
            }

            int mode = (int)__0;
            bool shouldRunOriginal = controller.HandleSetFullScreenMode(ref mode);
            __0 = (FullScreenMode)mode;
            return shouldRunOriginal;
        }

        internal static void GetFullScreenModePostfix(ref FullScreenMode __result)
        {
            DisplayAndFpsController controller = DisplayAndFpsController.Instance;
            if (controller == null)
            {
                return;
            }

            int mode = (int)__result;
            controller.HandleGetFullScreenMode(ref mode);
            __result = (FullScreenMode)mode;
        }
    }
}
