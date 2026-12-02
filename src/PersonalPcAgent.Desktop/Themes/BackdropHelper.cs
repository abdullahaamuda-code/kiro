using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Microsoft.Win32;
using Application = System.Windows.Application;
using Brushes = System.Windows.Media.Brushes;

namespace PersonalPcAgent.Desktop.Themes;

public enum SystemThemeMode { System, Dark, Light }

/// <summary>DWMWA_SYSTEMBACKDROP_TYPE values (Windows 11 22H2+, build 22621).</summary>
public enum BackdropKind { Mica = 2, Acrylic = 3, MicaAlt = 4 }

/// <summary>
/// Swaps Dark.xaml / Light.xaml at runtime for Kiro controls (LiveCallCapsule, TargetPickerWindow, ScreenBorderOverlay).
/// Do NOT merge Dark.xaml or Light.xaml in App.xaml; this helper owns that MergedDictionaries slot.
/// </summary>
internal static class BackdropThemeHelper
{
    private static ResourceDictionary? _active;
    private static SystemThemeMode _mode = SystemThemeMode.System;

    public static bool IsDark { get; private set; } = true;
    public static event Action<bool>? ThemeChanged;

    public static void Initialize(SystemThemeMode mode = SystemThemeMode.System)
    {
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (_mode == SystemThemeMode.System && e.Category == UserPreferenceCategory.General)
            {
                Application.Current.Dispatcher.Invoke(() => Apply(SystemThemeMode.System));
            }
        };
        Apply(mode);
    }

    public static void Apply(SystemThemeMode mode)
    {
        _mode = mode;
        var dark = mode switch
        {
            SystemThemeMode.Dark => true,
            SystemThemeMode.Light => false,
            _ => SystemUsesDark()
        };

        var next = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/Themes/{(dark ? "Dark" : "Light")}.xaml")
        };

        var merged = Application.Current.Resources.MergedDictionaries;
        merged.Add(next);
        if (_active is not null)
        {
            merged.Remove(_active);
        }
        _active = next;
        IsDark = dark;

        foreach (Window w in Application.Current.Windows)
        {
            Backdrop.Refresh(w);
        }
        ThemeChanged?.Invoke(dark);
    }

    private static bool SystemUsesDark() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                          "AppsUseLightTheme", 1) is int v && v == 0;
}

/// <summary>
/// Gives a window a real Windows 11 DWM system backdrop (MicaAlt / Acrylic) that follows any wallpaper.
/// Window requirements: WindowStyle=None, AllowsTransparency=False, and call Attach() before Show().
/// </summary>
public static class Backdrop
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMWCP_ROUND = 2;

    private static readonly ConditionalWeakTable<Window, StrongBox<BackdropKind>> Kinds = new();

    public static bool IsSupported => Environment.OSVersion.Version.Build >= 22621;

    public static void Attach(Window w, BackdropKind kind)
    {
        Kinds.AddOrUpdate(w, new StrongBox<BackdropKind>(kind));
        if (new WindowInteropHelper(w).Handle != IntPtr.Zero)
        {
            Refresh(w);
        }
        else
        {
            w.SourceInitialized += (_, _) => Refresh(w);
        }
    }

    public static void Refresh(Window w)
    {
        if (!Kinds.TryGetValue(w, out var kind))
        {
            return;
        }
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        if (!IsSupported)
        {
            w.SetResourceReference(Window.BackgroundProperty, "Brush.Surface.Fallback");
            return;
        }

        if (w.WindowStyle == WindowStyle.None)
        {
            w.Background = Brushes.Transparent;
            if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } ct)
            {
                ct.BackgroundColor = Colors.Transparent;
            }

            if (WindowChrome.GetWindowChrome(w) is null)
            {
                WindowChrome.SetWindowChrome(w, new WindowChrome
                {
                    GlassFrameThickness = new Thickness(-1),
                    CaptionHeight = 0,
                    ResizeBorderThickness = new Thickness(6),
                    CornerRadius = new CornerRadius(0),
                    UseAeroCaptionButtons = false
                });
            }
        }

        int dark = BackdropThemeHelper.IsDark ? 1 : 0, corner = DWMWCP_ROUND, type = (int)kind.Value;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref type, sizeof(int));
    }
}
