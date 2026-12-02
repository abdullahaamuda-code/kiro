using System.Windows;
using System.Windows.Media;
using Application = System.Windows.Application;
using Color = System.Windows.Media.Color;

namespace PersonalPcAgent.Desktop.Themes;

public enum AppThemeMode
{
    Dark,
    Light
}

/// <summary>
/// Manages Dark (default) and Light theme resource brushes with one calm muted sage-teal accent.
/// </summary>
public static class ThemeManager
{
    private static bool _kiroThemeInitialized;
    public static AppThemeMode CurrentTheme { get; private set; } = AppThemeMode.Dark;

    public static void ApplyTheme(AppThemeMode mode)
    {
        CurrentTheme = mode;
        var res = Application.Current?.Resources;
        if (res is null)
        {
            return;
        }

        var kiroMode = mode == AppThemeMode.Dark ? SystemThemeMode.Dark : SystemThemeMode.Light;
        if (!_kiroThemeInitialized)
        {
            _kiroThemeInitialized = true;
            BackdropThemeHelper.Initialize(kiroMode);
        }
        else
        {
            BackdropThemeHelper.Apply(kiroMode);
        }

        if (mode == AppThemeMode.Dark)
        {
            // High-opacity smoked glass keeps Quick Panel crisp over bright/busy desktop windows.
            SetBrush(res, "WindowBackdropBrush", Color.FromArgb(0xEB, 0x12, 0x14, 0x16));
            SetBrush(res, "ShellBackgroundBrush", Color.FromRgb(0x13, 0x16, 0x18));
            SetBrush(res, "NavRailBrush", Color.FromRgb(0x0E, 0x11, 0x13));
            SetBrush(res, "CardSurfaceBrush", Color.FromArgb(0xB3, 0x1B, 0x1E, 0x21));
            SetBrush(res, "CardElevatedBrush", Color.FromRgb(0x1E, 0x22, 0x26));
            SetBrush(res, "InputSurfaceBrush", Color.FromArgb(0x66, 0x00, 0x00, 0x00));
            SetBrush(res, "SubtleBorderBrush", Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "HoverSurfaceBrush", Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "PressedSurfaceBrush", Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));

            SetBrush(res, "TextPrimaryBrush", Color.FromRgb(0xE6, 0xED, 0xEF));
            SetBrush(res, "TextSecondaryBrush", Color.FromRgb(0xA9, 0xB6, 0xBB));
            SetBrush(res, "TextMutedBrush", Color.FromRgb(0x74, 0x84, 0x8B));

            // Teal-mint accent (only light source)
            SetBrush(res, "AccentBrush", Color.FromRgb(0x66, 0xBE, 0xB4));
            SetBrush(res, "AccentHoverBrush", Color.FromRgb(0x8F, 0xD3, 0xCA));
            SetBrush(res, "AccentPressedBrush", Color.FromRgb(0x4F, 0xA3, 0x9A));
            SetBrush(res, "AccentForegroundBrush", Color.FromRgb(0x0A, 0x14, 0x12));
            SetBrush(res, "AccentSoftBrush", Color.FromArgb(0x26, 0x66, 0xBE, 0xB4));

            SetBrush(res, "SuccessBrush", Color.FromRgb(0xA9, 0xC3, 0xA4));
            SetBrush(res, "SuccessSoftBrush", Color.FromArgb(0x22, 0xA9, 0xC3, 0xA4));
            SetBrush(res, "WarningBrush", Color.FromRgb(0xE0, 0xAE, 0x62));
            SetBrush(res, "WarningSoftBrush", Color.FromArgb(0x24, 0xE0, 0xAE, 0x62));
            SetBrush(res, "DangerBrush", Color.FromRgb(0xD9, 0x77, 0x6B));
            SetBrush(res, "DangerSoftBrush", Color.FromArgb(0x24, 0xD9, 0x77, 0x6B));

            SetBrush(res, "VisorSurfaceBrush", Color.FromRgb(0x0B, 0x0F, 0x12));
            SetBrush(res, "BotShellTopBrush", Color.FromRgb(0x22, 0x26, 0x2A));
            SetBrush(res, "BotShellBottomBrush", Color.FromRgb(0x16, 0x19, 0x1C));
        }
        else
        {
            // High-opacity frosted glass keeps Light mode legible over dark/busy windows.
            SetBrush(res, "WindowBackdropBrush", Color.FromArgb(0xED, 0xF5, 0xF7, 0xF8));
            SetBrush(res, "ShellBackgroundBrush", Color.FromRgb(0xF1, 0xF3, 0xF4));
            SetBrush(res, "NavRailBrush", Color.FromRgb(0xE8, 0xEB, 0xEE));
            SetBrush(res, "CardSurfaceBrush", Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "CardElevatedBrush", Color.FromRgb(0xF5, 0xF7, 0xF8));
            SetBrush(res, "InputSurfaceBrush", Color.FromArgb(0x0F, 0x00, 0x00, 0x00));
            SetBrush(res, "SubtleBorderBrush", Color.FromArgb(0x1A, 0x00, 0x00, 0x00));
            SetBrush(res, "HoverSurfaceBrush", Color.FromArgb(0x0F, 0x00, 0x00, 0x00));
            SetBrush(res, "PressedSurfaceBrush", Color.FromArgb(0x1A, 0x00, 0x00, 0x00));

            SetBrush(res, "TextPrimaryBrush", Color.FromRgb(0x16, 0x1A, 0x1D));
            SetBrush(res, "TextSecondaryBrush", Color.FromRgb(0x4A, 0x55, 0x5B));
            SetBrush(res, "TextMutedBrush", Color.FromRgb(0x6E, 0x7B, 0x82));

            SetBrush(res, "AccentBrush", Color.FromRgb(0x2F, 0x8A, 0x81));
            SetBrush(res, "AccentHoverBrush", Color.FromRgb(0x25, 0x73, 0x6B));
            SetBrush(res, "AccentPressedBrush", Color.FromRgb(0x1D, 0x5D, 0x56));
            SetBrush(res, "AccentForegroundBrush", Color.FromRgb(0xFF, 0xFF, 0xFF));
            SetBrush(res, "AccentSoftBrush", Color.FromArgb(0x20, 0x2F, 0x8A, 0x81));

            SetBrush(res, "SuccessBrush", Color.FromRgb(0x47, 0x78, 0x45));
            SetBrush(res, "SuccessSoftBrush", Color.FromArgb(0x20, 0x47, 0x78, 0x45));
            SetBrush(res, "WarningBrush", Color.FromRgb(0xA9, 0x70, 0x1F));
            SetBrush(res, "WarningSoftBrush", Color.FromArgb(0x22, 0xA9, 0x70, 0x1F));
            SetBrush(res, "DangerBrush", Color.FromRgb(0xB0, 0x4A, 0x3F));
            SetBrush(res, "DangerSoftBrush", Color.FromArgb(0x20, 0xB0, 0x4A, 0x3F));

            SetBrush(res, "VisorSurfaceBrush", Color.FromRgb(0x13, 0x17, 0x1A));
            SetBrush(res, "BotShellTopBrush", Color.FromRgb(0xFF, 0xFF, 0xFF));
            SetBrush(res, "BotShellBottomBrush", Color.FromRgb(0xE4, 0xE8, 0xEB));
        }
    }

    private static void SetBrush(ResourceDictionary res, string key, Color color)
    {
        res[key] = new SolidColorBrush(color);
    }
}
