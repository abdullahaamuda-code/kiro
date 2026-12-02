using System.Runtime.InteropServices;
using System.Text;
using PxRect = System.Drawing.Rectangle;

namespace Kiro.Interop;

/// <summary>Thin Win32 layer for the overlay, capsule and target picker. All rectangles are PHYSICAL pixels.</summary>
internal static class Native
{
    const int GWL_EXSTYLE = -20;
    const int WS_EX_TRANSPARENT = 0x00000020;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_LAYERED = 0x00080000;
    const int WS_EX_NOACTIVATE = 0x08000000;

    const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;      // Windows 10 2004 (build 19041)+

    const uint SWP_NOSIZE = 0x0001;
    const uint SWP_NOACTIVATE = 0x0010;
    const uint SWP_NOOWNERZORDER = 0x0200;
    static readonly IntPtr HWND_TOPMOST = new(-1);

    const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    const int DWMWA_CLOAKED = 14;
    const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }

    delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] static extern int SetWindowLong(IntPtr h, int index, int value);
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr h, uint affinity);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT rect);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder text, int max);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);

    static PxRect ToRect(RECT r) => new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);

    // ───────────── window styles ─────────────
    static void AddExStyle(IntPtr h, int add) => SetWindowLong(h, GWL_EXSTYLE, GetWindowLong(h, GWL_EXSTYLE) | add);

    /// <summary>Click-through, never activates, hidden from Alt-Tab.</summary>
    public static void MakeClickThrough(IntPtr h) =>
        AddExStyle(h, WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);

    /// <summary>Clickable but never steals focus from the app being watched.</summary>
    public static void MakeNoActivate(IntPtr h) => AddExStyle(h, WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);

    /// <summary>Keeps this window out of screenshots / screen-shares / captures. False on builds older than 19041.</summary>
    public static bool ExcludeFromCapture(IntPtr h) => SetWindowDisplayAffinity(h, WDA_EXCLUDEFROMCAPTURE);

    // ───────────── placement ─────────────
    public static void PlaceTopmost(IntPtr h, PxRect r) =>
        SetWindowPos(h, HWND_TOPMOST, r.X, r.Y, r.Width, r.Height, SWP_NOACTIVATE | SWP_NOOWNERZORDER);

    public static void MoveTopmost(IntPtr h, int x, int y) =>
        SetWindowPos(h, HWND_TOPMOST, x, y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);

    // ───────────── window queries ─────────────
    public static bool Exists(IntPtr h) => IsWindow(h);
    public static bool Minimized(IntPtr h) => IsIconic(h);
    public static bool Maximized(IntPtr h) => IsZoomed(h);

    /// <summary>
    /// The VISIBLE frame (DWMWA_EXTENDED_FRAME_BOUNDS). GetWindowRect includes invisible resize borders on Win10/11,
    /// which would leave the glow floating several pixels away from the window.
    /// </summary>
    public static bool GetFrameBounds(IntPtr h, out PxRect bounds)
    {
        if (DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT rc, Marshal.SizeOf<RECT>()) == 0
            || GetWindowRect(h, out rc))
        {
            bounds = ToRect(rc);
            return true;
        }
        bounds = default;
        return false;
    }

    public static PxRect MonitorBoundsOf(IntPtr hwnd)
    {
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        var mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        return GetMonitorInfo(mon, ref info) ? ToRect(info.rcMonitor) : default;
    }

    public static IntPtr MonitorOf(IntPtr hwnd) => MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);

    // ───────────── enumeration (for the target picker) ─────────────
    public static List<(IntPtr Handle, PxRect Bounds, bool Primary)> EnumMonitors()
    {
        var list = new List<(IntPtr Handle, PxRect Bounds, bool Primary)>();
        MonitorEnumProc callback = (IntPtr hMon, IntPtr hdc, ref RECT r, IntPtr data) =>
        {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            bool primary = GetMonitorInfo(hMon, ref info) && (info.dwFlags & 1) != 0;
            list.Add((hMon, ToRect(r), primary));
            return true;
        };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        return list;
    }

    /// <summary>Visible, titled, non-minimized, non-cloaked, non-tool top-level windows.</summary>
    public static List<(IntPtr Handle, uint Pid, string Title, PxRect Bounds)> EnumCandidateWindows()
    {
        var list = new List<(IntPtr Handle, uint Pid, string Title, PxRect Bounds)>();
        EnumWindowsProc callback = (hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            if ((GetWindowLong(hwnd, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;

            int len = GetWindowTextLength(hwnd);
            if (len <= 0) return true;
            var sb = new StringBuilder(len + 1);
            GetWindowText(hwnd, sb, sb.Capacity);
            string title = sb.ToString();
            if (title == "Program Manager") return true;

            if (!GetFrameBounds(hwnd, out var bounds) || bounds.Width < 80 || bounds.Height < 60) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            list.Add((hwnd, pid, title, bounds));
            return true;
        };
        EnumWindows(callback, IntPtr.Zero);
        return list;
    }
}
