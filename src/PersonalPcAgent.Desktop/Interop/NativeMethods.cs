using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Desktop.Services;

namespace PersonalPcAgent.Desktop.Interop;

internal static class NativeMethods
{
    public const int WmHotkey = 0x0312;
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModNoRepeat = 0x4000;
    public const uint VkSpace = 0x20;

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaSystemBackdropType = 38;
    private const uint WdaExcludeFromCapture = 0x00000011;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(nint hWnd, uint dwAffinity);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(nint hWnd, int id);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(System.Drawing.Point pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    private const uint MonitorDefaultToNearest = 2;
    private const int MdtEffectiveDpi = 0;

    public static void ExcludeWindowFromCapture(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != nint.Zero)
        {
            _ = SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
        }
    }

    public static void ApplyDarkWindowChrome(Window window, bool enableSystemBackdrop = false, bool isDark = true, bool transientAcrylic = false)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == nint.Zero)
        {
            return;
        }

        var dark = isDark ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

        var cornerPref = 2; // DWMWCP_ROUND
        _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref cornerPref, sizeof(int));

        if (enableSystemBackdrop)
        {
            var backdrop = transientAcrylic ? 3 : 2; // 3 = DWMSBT_TRANSIENTWINDOW (Acrylic), 2 = DWMSBT_MAINWINDOW (Mica)
            _ = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdrop, sizeof(int));
        }
    }

    public static ForegroundContextSnapshot? CaptureForegroundSnapshot(nint excludeWindowHandle)
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == nint.Zero || hwnd == excludeWindowHandle)
            {
                return null;
            }

            _ = GetWindowThreadProcessId(hwnd, out var pid);
            var titleBuilder = new StringBuilder(512);
            _ = GetWindowText(hwnd, titleBuilder, titleBuilder.Capacity);

            var processName = string.Empty;
            if (pid != 0)
            {
                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    processName = proc.ProcessName;
                }
                catch
                {
                    // Process may have exited or be protected.
                }
            }

            return new ForegroundContextSnapshot
            {
                WindowHandle = hwnd,
                ProcessId = (int)pid,
                ProcessName = processName,
                WindowTitle = titleBuilder.ToString(),
                CapturedAtUtc = DateTimeOffset.UtcNow
            };
        }
        catch
        {
            return null;
        }
    }

    public static string GetMonitorKey(System.Windows.Forms.Screen screen)
    {
        var cleanName = new string(screen.DeviceName.Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '-').ToArray());
        return $"{cleanName}|{screen.Bounds.Width}x{screen.Bounds.Height}";
    }

    public static double GetDpiScale(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != nint.Zero)
        {
            var winDpi = GetDpiForWindow(hwnd);
            if (winDpi > 0)
            {
                return winDpi / 96.0;
            }
        }

        var dpi = VisualTreeHelper.GetDpi(window);
        return dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
    }

    public static double GetDpiScaleForScreen(System.Windows.Forms.Screen screen)
    {
        try
        {
            var pt = new System.Drawing.Point(
                screen.Bounds.Left + screen.Bounds.Width / 2,
                screen.Bounds.Top + screen.Bounds.Height / 2);
            var hMon = MonitorFromPoint(pt, MonitorDefaultToNearest);
            if (hMon != nint.Zero && GetDpiForMonitor(hMon, MdtEffectiveDpi, out var dpiX, out _) == 0 && dpiX > 0)
            {
                return dpiX / 96.0;
            }
        }
        catch
        {
            // Fallback to window DPI below.
        }

        return 1.0;
    }

    public static Rect GetWorkAreaDips(Window referenceWindow, System.Windows.Forms.Screen screen)
    {
        var scale = GetDpiScaleForScreen(screen);
        if (scale <= 0)
        {
            scale = GetDpiScale(referenceWindow);
        }

        var wa = screen.WorkingArea;
        return new Rect(wa.Left / scale, wa.Top / scale, wa.Width / scale, wa.Height / scale);
    }

    public static System.Windows.Forms.Screen FindScreenForWindow(Window window)
    {
        var scale = GetDpiScale(window);
        var centerX = (int)((window.Left + (window.ActualWidth > 0 ? window.ActualWidth : window.Width) / 2.0) * scale);
        var centerY = (int)((window.Top + (window.ActualHeight > 0 ? window.ActualHeight : window.Height) / 2.0) * scale);
        return System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(centerX, centerY));
    }

    public static void RestoreOrDockPresence(Window presenceWindow, UiStateStore uiState)
    {
        var screens = System.Windows.Forms.Screen.AllScreens;
        var targetScreen = System.Windows.Forms.Screen.PrimaryScreen ?? screens[0];

        if (!string.IsNullOrWhiteSpace(uiState.LastMonitorKey))
        {
            var matched = screens.FirstOrDefault(s =>
                string.Equals(GetMonitorKey(s), uiState.LastMonitorKey, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                targetScreen = matched;
            }
        }

        var work = GetWorkAreaDips(presenceWindow, targetScreen);
        var width = presenceWindow.ActualWidth > 0 ? presenceWindow.ActualWidth : presenceWindow.Width;
        var height = presenceWindow.ActualHeight > 0 ? presenceWindow.ActualHeight : presenceWindow.Height;
        if (double.IsNaN(width) || width <= 0) width = 88;
        if (double.IsNaN(height) || height <= 0) height = 88;

        var monitorKey = GetMonitorKey(targetScreen);
        var saved = uiState.GetMonitorPosition(monitorKey);
        double targetLeft;
        double targetTop;

        if (saved is not null)
        {
            targetLeft = work.Left + saved.RelativeX;
            targetTop = work.Top + saved.RelativeY;
        }
        else
        {
            // Default: docked cleanly to bottom-right corner above taskbar (never centered).
            targetLeft = work.Right - width - 22;
            targetTop = work.Bottom - height - 22;
        }

        var padLeft = Math.Max(0, width - 92);
        var padTop = Math.Max(0, height - 92);
        presenceWindow.Left = Clamp(targetLeft, work.Left - padLeft + 8, Math.Max(work.Left + 8, work.Right - width - 8));
        presenceWindow.Top = Clamp(targetTop, work.Top - padTop + 8, Math.Max(work.Top + 8, work.Bottom - height - 8));
    }

    public static void SavePresencePosition(Window presenceWindow, UiStateStore uiState)
    {
        var screen = FindScreenForWindow(presenceWindow);
        var work = GetWorkAreaDips(presenceWindow, screen);
        var width = presenceWindow.ActualWidth > 0 ? presenceWindow.ActualWidth : 280;
        var height = presenceWindow.ActualHeight > 0 ? presenceWindow.ActualHeight : 188;

        var padLeft = Math.Max(0, width - 92);
        var padTop = Math.Max(0, height - 92);
        var clampedLeft = Clamp(presenceWindow.Left, work.Left - padLeft + 8, Math.Max(work.Left + 8, work.Right - width - 8));
        var clampedTop = Clamp(presenceWindow.Top, work.Top - padTop + 8, Math.Max(work.Top + 8, work.Bottom - height - 8));
        presenceWindow.Left = clampedLeft;
        presenceWindow.Top = clampedTop;

        var relX = clampedLeft - work.Left;
        var relY = clampedTop - work.Top;
        var onRight = (clampedLeft + width / 2.0) >= (work.Left + work.Width / 2.0);
        var onBottom = (clampedTop + height / 2.0) >= (work.Top + work.Height / 2.0);
        var edge = (onBottom ? "Bottom" : "Top") + (onRight ? "Right" : "Left");

        uiState.SetMonitorPosition(GetMonitorKey(screen), new MonitorDockPosition(relX, relY, edge));
    }

    public static void PositionQuickPanelCenteredOrSaved(Window quickPanel, UiStateStore uiState, bool forceCenter = false, bool isCompactBar = false)
    {
        var cursor = System.Windows.Forms.Cursor.Position;
        var screen = System.Windows.Forms.Screen.FromPoint(cursor);
        var work = GetWorkAreaDips(quickPanel, screen);
        var monitorKey = GetMonitorKey(screen);

        var panelW = uiState.QuickPanelWidth > 340 ? uiState.QuickPanelWidth : 460;
        var expandedH = uiState.QuickPanelHeight > 260 ? uiState.QuickPanelHeight : 460;
        double targetH;
        if (!forceCenter && uiState.UserPinnedPanelHeight >= 110)
        {
            targetH = uiState.UserPinnedPanelHeight;
        }
        else
        {
            targetH = isCompactBar ? 124 : expandedH;
        }

        quickPanel.BeginAnimation(Window.WidthProperty, null);
        quickPanel.BeginAnimation(Window.HeightProperty, null);
        quickPanel.Width = Math.Min(panelW, Math.Max(350, work.Width - 24));
        quickPanel.Height = Math.Min(targetH, Math.Max(110, work.Height - 24));

        double targetLeft;
        double targetTop;
        var saved = forceCenter ? null : uiState.GetQuickPanelPosition(monitorKey);
        if (saved is not null)
        {
            targetLeft = work.Left + saved.RelativeX;
            targetTop = work.Top + saved.RelativeY;
        }
        else
        {
            targetLeft = work.Left + (work.Width - quickPanel.Width) / 2.0;
            // Spotlight-style slightly above vertical center when compact, centered when expanded
            targetTop = targetH <= 150
                ? work.Top + Math.Max(48, work.Height * 0.28)
                : work.Top + (work.Height - quickPanel.Height) / 2.0;
        }

        quickPanel.Left = Clamp(targetLeft, work.Left + 12, Math.Max(work.Left + 12, work.Right - quickPanel.Width - 12));
        quickPanel.Top = Clamp(targetTop, work.Top + 12, Math.Max(work.Top + 12, work.Bottom - quickPanel.Height - 12));
    }

    public static void SaveQuickPanelPlacement(Window quickPanel, UiStateStore uiState, bool saveHeight = true, bool pinCustomHeight = false)
    {
        var screen = FindScreenForWindow(quickPanel);
        var work = GetWorkAreaDips(quickPanel, screen);
        var w = quickPanel.ActualWidth > 0 ? quickPanel.ActualWidth : quickPanel.Width;
        var h = quickPanel.ActualHeight > 0 ? quickPanel.ActualHeight : quickPanel.Height;

        var clampedLeft = Clamp(quickPanel.Left, work.Left + 12, Math.Max(work.Left + 12, work.Right - w - 12));
        var clampedTop = Clamp(quickPanel.Top, work.Top + 12, Math.Max(work.Top + 12, work.Bottom - h - 12));
        quickPanel.Left = clampedLeft;
        quickPanel.Top = clampedTop;

        uiState.QuickPanelWidth = w;
        if (saveHeight && h >= 110)
        {
            uiState.QuickPanelHeight = h;
        }

        if (pinCustomHeight && h >= 110)
        {
            uiState.UserPinnedPanelHeight = h;
        }

        uiState.SetQuickPanelPosition(GetMonitorKey(screen), new MonitorDockPosition(clampedLeft - work.Left, clampedTop - work.Top, "Custom"));
    }

    public static void PositionQuickPanelNextToPresence(Window quickPanel, Window presenceWindow)
    {
        var screen = FindScreenForWindow(presenceWindow);
        var work = GetWorkAreaDips(quickPanel, screen);

        var panelW = quickPanel.ActualWidth > 0 ? quickPanel.ActualWidth : (quickPanel.Width > 0 ? quickPanel.Width : 440);
        var panelH = quickPanel.ActualHeight > 0 ? quickPanel.ActualHeight : 320;
        var presW = presenceWindow.ActualWidth > 0 ? presenceWindow.ActualWidth : 88;
        var presH = presenceWindow.ActualHeight > 0 ? presenceWindow.ActualHeight : 88;

        var presCenterX = presenceWindow.Left + presW / 2.0;
        var presCenterY = presenceWindow.Top + presH / 2.0;
        var workCenterX = work.Left + work.Width / 2.0;
        var workCenterY = work.Top + work.Height / 2.0;

        const double gap = 10.0;
        double targetLeft = presCenterX >= workCenterX
            ? presenceWindow.Left - panelW - gap
            : presenceWindow.Left + presW + gap;

        double targetTop = presCenterY >= workCenterY
            ? (presenceWindow.Top + presH) - panelH
            : presenceWindow.Top;

        quickPanel.Left = Clamp(targetLeft, work.Left + 12, Math.Max(work.Left + 12, work.Right - panelW - 12));
        quickPanel.Top = Clamp(targetTop, work.Top + 12, Math.Max(work.Top + 12, work.Bottom - panelH - 12));
    }

    private static double Clamp(double value, double min, double max) =>
        value < min ? min : (value > max ? max : value);
}
