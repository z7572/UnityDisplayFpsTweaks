using System;
using Il2CppInterop.Runtime.InteropTypes;

namespace UnityEngine;

public class MonoBehaviour : Il2CppObjectBase
{
    public MonoBehaviour(IntPtr pointer) : base(pointer)
    {
    }
}

public enum FullScreenMode
{
    ExclusiveFullScreen = 0,
    FullScreenWindow = 1,
    MaximizedWindow = 2,
    Windowed = 3
}

public struct Resolution
{
    public int width { get; set; }
    public int height { get; set; }
    public int refreshRate { get; set; }
}

public class Display : Il2CppObjectBase
{
    public Display(IntPtr pointer) : base(pointer)
    {
    }

    public static Display main => null;
    public int systemWidth => 0;
    public int systemHeight => 0;
}

public static class Screen
{
    public static int width => 0;
    public static int height => 0;
    public static bool fullScreen { get; set; }
    public static FullScreenMode fullScreenMode { get; set; }
    public static Resolution currentResolution => default;

    public static void SetResolution(int width, int height, bool fullscreen)
    {
    }

    public static void SetResolution(int width, int height, bool fullscreen, int preferredRefreshRate)
    {
    }

    public static void SetResolution(int width, int height, FullScreenMode fullscreenMode)
    {
    }

    public static void SetResolution(int width, int height, FullScreenMode fullscreenMode, int preferredRefreshRate)
    {
    }
}

public static class Application
{
    public static bool isFocused => true;
    public static int targetFrameRate { get; set; }
}

public static class QualitySettings
{
    public static int vSyncCount { get; set; }
}

public static class Time
{
    public static float realtimeSinceStartup => 0f;
}
