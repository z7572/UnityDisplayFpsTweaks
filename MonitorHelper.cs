using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using UnityEngine;

namespace UnityDisplayFpsTweaks;

/// <summary>
/// Resolves monitor and work-area bounds, intercepts Alt+Enter via Win32 WndProc subclassing,
/// and manages Win32 borderless/windowed styles safely across 32-bit and 64-bit Windows.
/// </summary>
internal static class MonitorHelper
{
    private const uint MonitorDefaultToNearest = 2;
    private const int GwlpWndProc = -4;
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;

    private const uint WmSysKeyDown = 0x0104;
    private const uint WmSysChar = 0x0106;
    private const int VkMenu = 0x12;
    private const int VkReturn = 0x0D;

    private const int WsPopup = unchecked((int)0x80000000);
    private const int WsCaption = 0x00C00000;
    private const int WsThickFrame = 0x00040000;
    private const int WsMinimizeBox = 0x00020000;
    private const int WsMaximizeBox = 0x00010000;
    private const int WsSysMenu = 0x00080000;
    private const int WsBorder = 0x00800000;
    private const int WsDlgFrame = 0x00400000;
    private const int WsOverlappedWindow = WsCaption | WsSysMenu | WsThickFrame | WsMinimizeBox | WsMaximizeBox;
    private const int BorderStripMask = WsCaption | WsThickFrame | WsMinimizeBox | WsMaximizeBox | WsSysMenu | WsBorder | WsDlgFrame;

    private const int WsExTopMost = 0x00000008;
    private const int WsExDlgModalFrame = 0x00000001;
    private const int WsExWindowEdge = 0x00000100;
    private const int WsExClientEdge = 0x00000200;
    private const int WsExStaticEdge = 0x00020000;
    private const int ExStyleStripMask = WsExTopMost | WsExDlgModalFrame | WsExWindowEdge | WsExClientEdge | WsExStaticEdge;

    private static readonly IntPtr HwndNoTopMost = new IntPtr(-2);
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpNoOwnerZOrder = 0x0200;

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    private static readonly WndProcDelegate CustomWndProcDelegate = CustomWndProc;
    private static IntPtr _cachedWindowHandle = IntPtr.Zero;
    private static IntPtr _hookedHwnd = IntPtr.Zero;
    private static IntPtr _originalWndProc = IntPtr.Zero;
    private static volatile bool _interceptAltEnter;
    private static int _altEnterPressCount;

    public static bool IsWndProcHookInstalled
    {
        get
        {
            IntPtr hwnd = _hookedHwnd;
            return hwnd != IntPtr.Zero && IsWindow(hwnd) && _originalWndProc != IntPtr.Zero;
        }
    }

    public static bool HasGameWindow()
    {
        return FindGameWindowHandle() != IntPtr.Zero;
    }

    public static bool SyncAltEnterHook(bool shouldIntercept)
    {
        _interceptAltEnter = shouldIntercept;

        if (!shouldIntercept)
        {
            UninstallAltEnterHook();
            return false;
        }

        return EnsureAltEnterHookInstalled();
    }

    public static bool TryConsumeAltEnterPress()
    {
        return Interlocked.Exchange(ref _altEnterPressCount, 0) > 0;
    }

    public static void UninstallAltEnterHook()
    {
        _interceptAltEnter = false;
        Interlocked.Exchange(ref _altEnterPressCount, 0);

        IntPtr hwnd = _hookedHwnd;
        IntPtr orig = _originalWndProc;
        if (hwnd == IntPtr.Zero || orig == IntPtr.Zero)
        {
            _hookedHwnd = IntPtr.Zero;
            _originalWndProc = IntPtr.Zero;
            return;
        }

        try
        {
            if (IsWindow(hwnd))
            {
                IntPtr ourProc = Marshal.GetFunctionPointerForDelegate(CustomWndProcDelegate);
                if (GetWindowPointer(hwnd, GwlpWndProc) == ourProc)
                {
                    SetWindowPointer(hwnd, GwlpWndProc, orig);
                }
            }
        }
        catch
        {
            // Ignore cleanup errors on shutdown.
        }
        finally
        {
            _hookedHwnd = IntPtr.Zero;
            _originalWndProc = IntPtr.Zero;
        }
    }

    public static bool IsAltEnterCurrentlyDown()
    {
        try
        {
            return (GetAsyncKeyState(VkMenu) & 0x8000) != 0 &&
                   (GetAsyncKeyState(VkReturn) & 0x8000) != 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryGetNativeMonitorResolution(out int width, out int height)
    {
        if (TryGetMonitorBounds(out _, out _, out width, out height))
        {
            return true;
        }

        try
        {
            Display main = Display.main;
            if (main != null && main.systemWidth > 0 && main.systemHeight > 0)
            {
                width = main.systemWidth;
                height = main.systemHeight;
                return true;
            }
        }
        catch
        {
            // Fallback below if Display.main is stripped or unavailable.
        }

        try
        {
            Resolution current = Screen.currentResolution;
            if (current.width > 0 && current.height > 0)
            {
                width = current.width;
                height = current.height;
                return true;
            }
        }
        catch
        {
            // Ignore.
        }

        width = 0;
        height = 0;
        return false;
    }

    public static bool TryGetWorkAreaBounds(out int left, out int top, out int width, out int height)
    {
        left = 0;
        top = 0;
        width = 0;
        height = 0;

        try
        {
            IntPtr hwnd = FindGameWindowHandle();
            if (hwnd == IntPtr.Zero || !TryGetMonitorInfoForWindow(hwnd, out MONITORINFO info))
            {
                return false;
            }

            RECT work = info.rcWork;
            int w = work.Right - work.Left;
            int h = work.Bottom - work.Top;
            if (w <= 0 || h <= 0)
            {
                return false;
            }

            left = work.Left;
            top = work.Top;
            width = w;
            height = h;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryGetWorkAreaSize(out int width, out int height)
    {
        return TryGetWorkAreaBounds(out _, out _, out width, out height);
    }

    /// <summary>
    /// Applies Win32 WS_POPUP borderless style and sizes/positions the window within either
    /// the full monitor (useWorkArea = false) or the taskbar-excluding work area (useWorkArea = true).
    /// Returns true if a style or geometry change was applied.
    /// </summary>
    public static bool EnsureWin32BorderlessWindow(int targetWidth, int targetHeight, bool useWorkArea, bool matchBoundsOrigin)
    {
        try
        {
            IntPtr hwnd = FindGameWindowHandle();
            if (hwnd == IntPtr.Zero || !TryGetMonitorInfoForWindow(hwnd, out MONITORINFO info))
            {
                return false;
            }

            RECT bounds = useWorkArea ? info.rcWork : info.rcMonitor;
            int boundsWidth = bounds.Right - bounds.Left;
            int boundsHeight = bounds.Bottom - bounds.Top;
            if (boundsWidth <= 0 || boundsHeight <= 0)
            {
                return false;
            }

            int width = targetWidth > 0 ? Math.Min(targetWidth, boundsWidth) : boundsWidth;
            int height = targetHeight > 0 ? Math.Min(targetHeight, boundsHeight) : boundsHeight;
            if (matchBoundsOrigin)
            {
                width = boundsWidth;
                height = boundsHeight;
            }

            int x = matchBoundsOrigin ? bounds.Left : bounds.Left + Math.Max(0, (boundsWidth - width) / 2);
            int y = matchBoundsOrigin ? bounds.Top : bounds.Top + Math.Max(0, (boundsHeight - height) / 2);

            int style = GetWindowStyle(hwnd, GwlStyle);
            int exStyle = GetWindowStyle(hwnd, GwlExStyle);
            int desiredStyle = (style & ~BorderStripMask) | WsPopup;
            int desiredExStyle = exStyle & ~ExStyleStripMask;

            bool styleChanged = style != desiredStyle || exStyle != desiredExStyle;
            bool rectChanged = !GetWindowRect(hwnd, out RECT curRect) ||
                               curRect.Left != x || curRect.Top != y ||
                               (curRect.Right - curRect.Left) != width ||
                               (curRect.Bottom - curRect.Top) != height;

            if (!styleChanged && !rectChanged)
            {
                return false;
            }

            if (style != desiredStyle)
            {
                SetWindowStyle(hwnd, GwlStyle, desiredStyle);
            }

            if (exStyle != desiredExStyle)
            {
                SetWindowStyle(hwnd, GwlExStyle, desiredExStyle);
            }

            SetWindowPos(
                hwnd,
                HwndNoTopMost,
                x,
                y,
                width,
                height,
                SwpFrameChanged | SwpNoActivate | SwpNoOwnerZOrder | SwpShowWindow);

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Restores normal bordered window style and clamps/centers the window inside the work area if needed.
    /// </summary>
    public static bool EnsureWin32WindowedBorders()
    {
        try
        {
            IntPtr hwnd = FindGameWindowHandle();
            if (hwnd == IntPtr.Zero)
            {
                return false;
            }

            int style = GetWindowStyle(hwnd, GwlStyle);
            bool needsStyleRestore = (style & WsCaption) != WsCaption || (style & WsThickFrame) != WsThickFrame || (style & WsPopup) != 0;

            if (needsStyleRestore)
            {
                int desiredStyle = (style & ~WsPopup) | WsOverlappedWindow;
                SetWindowStyle(hwnd, GwlStyle, desiredStyle);
            }

            bool movedOrResized = false;
            if (TryGetMonitorInfoForWindow(hwnd, out MONITORINFO info) && GetWindowRect(hwnd, out RECT cur))
            {
                RECT work = info.rcWork;
                int workW = work.Right - work.Left;
                int workH = work.Bottom - work.Top;
                int curW = cur.Right - cur.Left;
                int curH = cur.Bottom - cur.Top;

                if (curW > workW || curH > workH || cur.Left < work.Left || cur.Top < work.Top || cur.Right > work.Right || cur.Bottom > work.Bottom)
                {
                    int newW = Math.Min(curW, workW);
                    int newH = Math.Min(curH, workH);
                    int newX = work.Left + Math.Max(0, (workW - newW) / 2);
                    int newY = work.Top + Math.Max(0, (workH - newH) / 2);

                    SetWindowPos(
                        hwnd,
                        HwndNoTopMost,
                        newX,
                        newY,
                        newW,
                        newH,
                        SwpFrameChanged | SwpNoActivate | SwpNoOwnerZOrder | SwpShowWindow);
                    movedOrResized = true;
                }
            }

            if (needsStyleRestore && !movedOrResized)
            {
                SetWindowPos(
                    hwnd,
                    HwndNoTopMost,
                    0,
                    0,
                    0,
                    0,
                    SwpFrameChanged | SwpNoMove | SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder);
            }

            return needsStyleRestore || movedOrResized;
        }
        catch
        {
            return false;
        }
    }

    public static string GetWindowDiagnostics()
    {
        try
        {
            IntPtr hwnd = FindGameWindowHandle();
            if (hwnd == IntPtr.Zero)
            {
                return "hwnd=none";
            }

            int style = GetWindowStyle(hwnd, GwlStyle);
            int exStyle = GetWindowStyle(hwnd, GwlExStyle);
            string winRectText = GetWindowRect(hwnd, out RECT wr)
                ? $"{wr.Left},{wr.Top} {wr.Right - wr.Left}x{wr.Bottom - wr.Top}"
                : "unknown";

            string monRectText = "unknown";
            string workRectText = "unknown";
            if (TryGetMonitorInfoForWindow(hwnd, out MONITORINFO info))
            {
                RECT mr = info.rcMonitor;
                RECT wrk = info.rcWork;
                monRectText = $"{mr.Left},{mr.Top} {mr.Right - mr.Left}x{mr.Bottom - mr.Top}";
                workRectText = $"{wrk.Left},{wrk.Top} {wrk.Right - wrk.Left}x{wrk.Bottom - wrk.Top}";
            }

            return $"hwnd=0x{hwnd.ToInt64():X}, style=0x{unchecked((uint)style):X8}, exStyle=0x{unchecked((uint)exStyle):X8}, win=[{winRectText}], monitor=[{monRectText}], work=[{workRectText}]";
        }
        catch (Exception ex)
        {
            return $"winDiagError={ex.Message}";
        }
    }

    private static bool EnsureAltEnterHookInstalled()
    {
        try
        {
            IntPtr hwnd = FindGameWindowHandle();
            if (hwnd == IntPtr.Zero)
            {
                return false;
            }

            if (_hookedHwnd == hwnd && _originalWndProc != IntPtr.Zero)
            {
                return true;
            }

            if (_hookedHwnd != IntPtr.Zero && _hookedHwnd != hwnd)
            {
                UninstallAltEnterHook();
                _interceptAltEnter = true;
            }

            IntPtr ourProc = Marshal.GetFunctionPointerForDelegate(CustomWndProcDelegate);
            IntPtr currentProc = GetWindowPointer(hwnd, GwlpWndProc);
            if (currentProc == IntPtr.Zero || currentProc == ourProc)
            {
                return currentProc == ourProc;
            }

            IntPtr previous = SetWindowPointer(hwnd, GwlpWndProc, ourProc);
            if (previous == IntPtr.Zero)
            {
                return false;
            }

            _hookedHwnd = hwnd;
            _originalWndProc = previous;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static IntPtr CustomWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (_interceptAltEnter &&
            (msg == WmSysKeyDown || msg == WmSysChar) &&
            wParam.ToInt64() == VkReturn)
        {
            long lp = lParam.ToInt64();
            bool altHeld = (lp & (1L << 29)) != 0 || (GetAsyncKeyState(VkMenu) & 0x8000) != 0;
            if (altHeld)
            {
                if (msg == WmSysKeyDown)
                {
                    bool isRepeat = (lp & (1L << 30)) != 0;
                    if (!isRepeat)
                    {
                        Interlocked.Increment(ref _altEnterPressCount);
                    }
                }

                return IntPtr.Zero;
            }
        }

        IntPtr orig = _originalWndProc;
        return orig != IntPtr.Zero
            ? CallWindowProc(orig, hwnd, msg, wParam, lParam)
            : DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private static bool TryGetMonitorBounds(out int left, out int top, out int width, out int height)
    {
        left = 0;
        top = 0;
        width = 0;
        height = 0;

        try
        {
            IntPtr hwnd = FindGameWindowHandle();
            if (hwnd == IntPtr.Zero || !TryGetMonitorInfoForWindow(hwnd, out MONITORINFO info))
            {
                return false;
            }

            RECT mr = info.rcMonitor;
            int w = mr.Right - mr.Left;
            int h = mr.Bottom - mr.Top;
            if (w <= 0 || h <= 0)
            {
                return false;
            }

            left = mr.Left;
            top = mr.Top;
            width = w;
            height = h;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetMonitorInfoForWindow(IntPtr hwnd, out MONITORINFO info)
    {
        info = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
        IntPtr hMonitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        return hMonitor != IntPtr.Zero && GetMonitorInfo(hMonitor, ref info);
    }

    private static IntPtr FindGameWindowHandle()
    {
        if (_cachedWindowHandle != IntPtr.Zero &&
            IsWindow(_cachedWindowHandle) &&
            !IsNonGameWindowClass(GetWindowClassName(_cachedWindowHandle)))
        {
            return _cachedWindowHandle;
        }

        _cachedWindowHandle = IntPtr.Zero;
        uint currentPid = (uint)Process.GetCurrentProcess().Id;

        IntPtr active = GetActiveWindow();
        if (IsGameWindowCandidate(active, currentPid))
        {
            _cachedWindowHandle = active;
            return active;
        }

        IntPtr mainHandle = Process.GetCurrentProcess().MainWindowHandle;
        if (IsGameWindowCandidate(mainHandle, currentPid))
        {
            _cachedWindowHandle = mainHandle;
            return mainHandle;
        }

        IntPtr unityWindow = IntPtr.Zero;
        IntPtr fallbackWindow = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (!IsGameWindowCandidate(hwnd, currentPid) || !IsWindowVisible(hwnd))
            {
                return true;
            }

            if (string.Equals(GetWindowClassName(hwnd), "UnityWndClass", StringComparison.Ordinal))
            {
                unityWindow = hwnd;
                return false;
            }

            if (fallbackWindow == IntPtr.Zero)
            {
                fallbackWindow = hwnd;
            }

            return true;
        }, IntPtr.Zero);

        IntPtr found = unityWindow != IntPtr.Zero ? unityWindow : fallbackWindow;
        if (found != IntPtr.Zero)
        {
            _cachedWindowHandle = found;
        }

        return found;
    }

    private static bool IsProcessWindow(IntPtr hwnd, uint expectedPid)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
        {
            return false;
        }

        GetWindowThreadProcessId(hwnd, out uint pid);
        return pid == expectedPid;
    }

    private static bool IsGameWindowCandidate(IntPtr hwnd, uint expectedPid)
    {
        return IsProcessWindow(hwnd, expectedPid) && !IsNonGameWindowClass(GetWindowClassName(hwnd));
    }

    private static string GetWindowClassName(IntPtr hwnd)
    {
        try
        {
            var className = new StringBuilder(256);
            return GetClassName(hwnd, className, className.Capacity) > 0 ? className.ToString() : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool IsNonGameWindowClass(string className)
    {
        return string.Equals(className, "ConsoleWindowClass", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(className, "IME", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(className, "MSCTFIME UI", StringComparison.OrdinalIgnoreCase);
    }

    private static int GetWindowStyle(IntPtr hwnd, int index)
    {
        if (IntPtr.Size == 8)
        {
            return unchecked((int)GetWindowLongPtr64(hwnd, index).ToInt64());
        }

        return GetWindowLong32(hwnd, index);
    }

    private static void SetWindowStyle(IntPtr hwnd, int index, int value)
    {
        if (IntPtr.Size == 8)
        {
            SetWindowLongPtr64(hwnd, index, new IntPtr(unchecked((long)(uint)value)));
        }
        else
        {
            SetWindowLong32(hwnd, index, value);
        }
    }

    private static IntPtr GetWindowPointer(IntPtr hwnd, int index)
    {
        return IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, index) : new IntPtr(GetWindowLong32(hwnd, index));
    }

    private static IntPtr SetWindowPointer(IntPtr hwnd, int index, IntPtr value)
    {
        return IntPtr.Size == 8
            ? SetWindowLongPtr64(hwnd, index, value)
            : new IntPtr(SetWindowLong32(hwnd, index, value.ToInt32()));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern IntPtr GetActiveWindow();

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
    private static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
}
