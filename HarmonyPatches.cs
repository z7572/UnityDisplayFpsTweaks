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

    [ThreadStatic]
    private static int _displaySetterDepth;

    public static void Install(ManualLogSource log)
    {
        if (_harmony != null)
        {
            return;
        }

        _harmony = new Harmony(PluginInfo.Guid);

        MethodInfo displayPostfix = typeof(HarmonyPatches).GetMethod(nameof(DisplaySetterPostfix), BindingFlags.Static | BindingFlags.NonPublic);
        MethodInfo displayFinalizer = typeof(HarmonyPatches).GetMethod(nameof(DisplaySetterFinalizer), BindingFlags.Static | BindingFlags.NonPublic);

        PatchSetResolution(log, displayPostfix, displayFinalizer);
#if !LEGACY_UNITY
        PatchStaticPropertySetter(
            log,
            typeof(Screen),
            "fullScreenMode",
            typeof(FullScreenModeHooks).GetMethod(nameof(FullScreenModeHooks.SetFullScreenModePrefix), BindingFlags.Static | BindingFlags.NonPublic),
            displayPostfix,
            displayFinalizer);
#endif
        PatchStaticPropertySetter(
            log,
            typeof(Screen),
            "fullScreen",
            typeof(HarmonyPatches).GetMethod(nameof(SetFullScreenPrefix), BindingFlags.Static | BindingFlags.NonPublic),
            displayPostfix,
            displayFinalizer);
#if !LEGACY_UNITY
        PatchStaticPropertyGetter(
            log,
            typeof(Screen),
            "fullScreenMode",
            typeof(FullScreenModeHooks).GetMethod(nameof(FullScreenModeHooks.GetFullScreenModePostfix), BindingFlags.Static | BindingFlags.NonPublic));
#endif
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

    private static void PatchSetResolution(ManualLogSource log, MethodInfo postfix, MethodInfo finalizer)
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
#if !LEGACY_UNITY
        MethodInfo modePrefix = null;
#endif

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
                if (TryPatch(log, method, boolPrefix, postfix, finalizer))
                {
                    patchedCount++;
                }
            }
#if !LEGACY_UNITY
            else if (modeParamType.FullName == "UnityEngine.FullScreenMode")
            {
                modePrefix ??= typeof(FullScreenModeHooks).GetMethod(
                    nameof(FullScreenModeHooks.SetResolutionFullScreenModePrefix),
                    BindingFlags.Static | BindingFlags.NonPublic);

                if (TryPatch(log, method, modePrefix, postfix, finalizer))
                {
                    patchedCount++;
                }
            }
#endif
        }

        if (patchedCount == 0)
        {
            log.LogWarning("No Screen.SetResolution overloads could be patched; relying on fallback state checks.");
        }
    }

    private static void PatchStaticPropertySetter(ManualLogSource log, Type targetType, string propertyName, MethodInfo prefix, MethodInfo postfix = null, MethodInfo finalizer = null)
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

            TryPatch(log, setter, prefix, postfix, finalizer);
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

    private static bool TryPatch(ManualLogSource log, MethodBase original, MethodInfo prefix, MethodInfo postfix = null, MethodInfo finalizer = null)
    {
        try
        {
            _harmony.Patch(
                original,
                prefix: prefix != null ? new HarmonyMethod(prefix) : null,
                postfix: postfix != null ? new HarmonyMethod(postfix) : null,
                finalizer: finalizer != null ? new HarmonyMethod(finalizer) : null);
            return true;
        }
        catch (Exception ex)
        {
            log.LogWarning($"Harmony patch skipped for {original.DeclaringType?.Name}.{original.Name}: {ex.Message}");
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

    private static bool EnterDisplaySetter()
    {
        bool isOutermost = _displaySetterDepth == 0;
        _displaySetterDepth++;
        return isOutermost;
    }

    private static void DisplaySetterPostfix()
    {
        // Only run once when the outermost display-setter call finishes.
        // Unity Screen.SetResolution overloads internally delegate to one another.
        if (_displaySetterDepth == 1)
        {
            DisplayAndFpsController.Instance?.OnDisplaySetterCompleted();
        }
    }

    private static void DisplaySetterFinalizer()
    {
        if (_displaySetterDepth > 0)
        {
            _displaySetterDepth--;
        }
    }

    private static bool SetResolutionBoolPrefix(int __0, int __1, bool __2)
    {
        if (!EnterDisplaySetter())
        {
            return true;
        }

        DisplayAndFpsController controller = DisplayAndFpsController.Instance;
        return controller == null || controller.HandleSetResolutionBool(__0, __1, __2);
    }

    private static bool SetFullScreenPrefix(bool __0)
    {
        if (!EnterDisplaySetter())
        {
            return true;
        }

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

#if !LEGACY_UNITY
    /// <summary>
    /// Isolated in a nested type so Unity 5.x/2017 Mono runtimes without UnityEngine.FullScreenMode
    /// never JIT-load the enum unless a matching overload exists.
    /// </summary>
    private static class FullScreenModeHooks
    {
        internal static bool SetResolutionFullScreenModePrefix(ref int __0, ref int __1, ref FullScreenMode __2)
        {
            if (!EnterDisplaySetter())
            {
                return true;
            }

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
            if (!EnterDisplaySetter())
            {
                return true;
            }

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
#endif
}
