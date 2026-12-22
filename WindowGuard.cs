using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace TuneHalo;

/// <summary>
/// Keeps a floating window reachable: brings it back when the monitor layout changes under it and,
/// for bubbles, puts it back above any window that covers it (other topmost windows included).
/// </summary>
internal sealed class WindowGuard
{
    private readonly Window _window;
    private readonly IntPtr _handle;
    private readonly bool _alwaysOnTop;
    private readonly Func<(double? Left, double? Top)> _saved;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly WinEventProc _onForeground; // field: the native hook needs the delegate to stay alive
    private readonly IntPtr _hook;
    private string _layout = MonitorLayout();

    /// <param name="saved">Position chosen by the user; restored when a monitor comes back.</param>
    public WindowGuard(Window window, bool alwaysOnTop, Func<(double? Left, double? Top)> saved)
    {
        _window = window;
        _handle = new WindowInteropHelper(window).Handle;
        _alwaysOnTop = alwaysOnTop;
        _saved = saved;
        _onForeground = (_, _, _, _, _, _, _) => _window.Dispatcher.BeginInvoke(KeepOnTop);
        if (alwaysOnTop) _hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _onForeground, 0, 0, 0);
        _timer.Tick += (_, _) => Check();
        _timer.Start();
        window.Closed += (_, _) =>
        {
            _timer.Stop();
            if (_hook != IntPtr.Zero) UnhookWinEvent(_hook);
        };
        Check();
    }

    private void Check()
    {
        if (!_window.IsVisible) return;
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        KeepOnScreen();
        KeepOnTop();
    }

    // ---- position ----

    /// <summary>Moves a shown window to the middle of the screen the mouse is on.</summary>
    public static void CenterOnCursorScreen(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetCursorPos(out var cursor) || !GetWindowRect(handle, out var r)) return;
        if (!GetMonitorInfo(MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST), ref mi)) return;
        var wa = mi.rcWork;
        int x = (wa.Left + wa.Right - (r.Right - r.Left)) / 2, y = (wa.Top + wa.Bottom - (r.Bottom - r.Top)) / 2;
        SetWindowPos(handle, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    private void KeepOnScreen()
    {
        if (GetAsyncKeyState(VK_LBUTTON) < 0 || GetAsyncKeyState(VK_RBUTTON) < 0) return; // maybe being dragged

        string layout = MonitorLayout();
        if (layout.Length == 0) return; // no monitor at all (sleep, session switch)
        if (layout != _layout)
        {
            _layout = layout;
            if (_saved() is ({ } left, { } top)) { _window.Left = left; _window.Top = top; }
        }

        if (!GetWindowRect(_handle, out var r)) return;
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        var centre = new POINT { X = r.Left + w / 2, Y = r.Top + h / 2 };
        if (MonitorFromPoint(centre, MONITOR_DEFAULTTONULL) != IntPtr.Zero) return;

        // Off every monitor: move to the closest one. Not saved, so the chosen spot is kept for later.
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(MonitorFromPoint(centre, MONITOR_DEFAULTTONEAREST), ref mi)) return;
        var wa = mi.rcWork;
        int x = Math.Clamp(r.Left, wa.Left, Math.Max(wa.Left, wa.Right - w));
        int y = Math.Clamp(r.Top, wa.Top, Math.Max(wa.Top, wa.Bottom - h));
        SetWindowPos(_handle, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    private static string MonitorLayout()
    {
        var sb = new StringBuilder();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr _, IntPtr _, ref RECT r, IntPtr _) =>
        {
            sb.Append(r.Left).Append(',').Append(r.Top).Append(',').Append(r.Right).Append(',').Append(r.Bottom).Append(';');
            return true;
        }, IntPtr.Zero);
        return sb.ToString();
    }

    // ---- z-order ----

    private void KeepOnTop()
    {
        if (!_alwaysOnTop || !_window.IsVisible) return;
        bool topmost = (GetWindowLong(_handle, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
        if (topmost && !IsCovered()) return;
        SetWindowPos(_handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
    }

    /// <summary>True when another application overlaps the window. Our own menus, tooltips and panels may stay above.</summary>
    private bool IsCovered()
    {
        if (!GetWindowRect(_handle, out var me)) return false;
        bool covered = false;
        int guard = 0;
        for (var h = GetWindow(_handle, GW_HWNDPREV); h != IntPtr.Zero && guard++ < 2000; h = GetWindow(h, GW_HWNDPREV))
        {
            if (!IsWindowVisible(h) || !GetWindowRect(h, out var r)) continue;
            if (r.Left >= me.Right || r.Right <= me.Left || r.Top >= me.Bottom || r.Bottom <= me.Top) continue;
            if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == (uint)Environment.ProcessId) return false;
            if (IsSiblingBubble(h)) continue;
            covered = true;
        }
        return covered;
    }

    /// <summary>The QuotaHalo and TuneHalo bubbles must not fight each other when they overlap (both get centred).</summary>
    private static bool IsSiblingBubble(IntPtr h)
    {
        var title = new StringBuilder(64);
        GetWindowText(h, title, title.Capacity);
        return title.ToString() is "QuotaHalo Bubble" or "TuneHalo";
    }

    // ---- interop ----

    private const int GWL_EXSTYLE = -20, WS_EX_TOPMOST = 0x8, VK_LBUTTON = 1, VK_RBUTTON = 2, DWMWA_CLOAKED = 14;
    private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200;
    private const uint GW_HWNDPREV = 3, EVENT_SYSTEM_FOREGROUND = 3, MONITOR_DEFAULTTONULL = 0, MONITOR_DEFAULTTONEAREST = 2;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    private delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd, int obj, int child, uint thread, uint time);
    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT p, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr m, ref MONITORINFO mi);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc proc, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
}
