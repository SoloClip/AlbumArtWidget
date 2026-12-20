using System;
using System.Runtime.InteropServices;
using static AlbumArtWidget.NativeMethods;

namespace AlbumArtWidget;

/// <summary>Same order as the ABE_* constants.</summary>
internal enum TaskbarEdge { Left = 0, Top = 1, Right = 2, Bottom = 3 }

/// <summary>A snapshot of the primary taskbar, in physical pixels.</summary>
internal sealed class TaskbarInfo
{
    public IntPtr Handle { get; private init; }
    public RECT Bounds { get; private init; }
    public IntPtr Monitor { get; private init; }
    public RECT MonitorBounds { get; private init; }
    public TaskbarEdge Edge { get; private init; }
    public bool AutoHide { get; private init; }

    /// <summary>Auto-hidden (slid off screen) or not visible at all.</summary>
    public bool IsHidden { get; private init; }

    /// <summary>DPI scale of the taskbar's monitor (1.0 = 96 DPI).</summary>
    public double Scale { get; private init; }

    /// <summary>The notification area (system tray), when Windows exposes a believable rectangle for it.</summary>
    public RECT? Tray { get; private init; }

    public bool IsHorizontal => Edge is TaskbarEdge.Top or TaskbarEdge.Bottom;
    public int Thickness => IsHorizontal ? Bounds.Height : Bounds.Width;

    public static TaskbarInfo? Query()
    {
        IntPtr taskbar = FindWindow("Shell_TrayWnd", null);
        if (taskbar == IntPtr.Zero || !GetWindowRect(taskbar, out RECT bounds) || bounds.IsEmpty) return null;

        var position = new APPBARDATA { cbSize = (uint)Marshal.SizeOf<APPBARDATA>(), hWnd = taskbar };
        var edge = TaskbarEdge.Bottom;
        if (SHAppBarMessage(ABM_GETTASKBARPOS, ref position) != UIntPtr.Zero && position.uEdge <= 3)
            edge = (TaskbarEdge)position.uEdge;

        var state = new APPBARDATA { cbSize = (uint)Marshal.SizeOf<APPBARDATA>(), hWnd = taskbar };
        bool autoHide = (SHAppBarMessage(ABM_GETSTATE, ref state).ToUInt64() & ABS_AUTOHIDE) != 0;

        IntPtr monitor = MonitorFromWindow(taskbar, MONITOR_DEFAULTTOPRIMARY);
        var monitorInfo = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo)) return null;

        double scale = 1.0;
        try
        {
            if (GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX > 0)
                scale = dpiX / 96.0;
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }

        bool horizontal = edge is TaskbarEdge.Top or TaskbarEdge.Bottom;
        RECT screen = monitorInfo.rcMonitor;
        int thickness = horizontal ? bounds.Height : bounds.Width;
        int visibleThickness = horizontal
            ? Math.Min(bounds.Bottom, screen.Bottom) - Math.Max(bounds.Top, screen.Top)
            : Math.Min(bounds.Right, screen.Right) - Math.Max(bounds.Left, screen.Left);
        bool hidden = !IsWindowVisible(taskbar) || visibleThickness < thickness * 0.6;

        // The tray's Win32 window still exists on Windows 11 (the visible tray is XAML), so sanity-check its rectangle.
        RECT? tray = null;
        IntPtr trayWindow = FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        if (trayWindow != IntPtr.Zero && GetWindowRect(trayWindow, out RECT t) && !t.IsEmpty)
        {
            bool plausible = horizontal
                ? t.Left > bounds.Left + bounds.Width * 0.3 && t.Right <= bounds.Right + 4 && t.Width < bounds.Width * 0.7
                : t.Top > bounds.Top + bounds.Height * 0.3 && t.Bottom <= bounds.Bottom + 4 && t.Height < bounds.Height * 0.7;
            if (plausible) tray = t;
        }

        return new TaskbarInfo
        {
            Handle = taskbar,
            Bounds = bounds,
            Monitor = monitor,
            MonitorBounds = screen,
            Edge = edge,
            AutoHide = autoHide,
            IsHidden = hidden,
            Scale = scale,
            Tray = tray,
        };
    }
}
