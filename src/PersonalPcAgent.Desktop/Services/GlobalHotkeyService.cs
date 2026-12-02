using System.Runtime.InteropServices;
using System.Windows.Interop;
using PersonalPcAgent.Desktop.Interop;

namespace PersonalPcAgent.Desktop.Services;

/// <summary>
/// Registers a configurable Win32 global hotkey via a dedicated message-only HwndSource.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int HotkeyId = 0x5041; // 'PA'
    private readonly HwndSource _hwndSource;
    private bool _registered;
    private bool _disposed;

    public event EventHandler? HotkeyPressed;

    public bool IsRegistered => _registered;
    public string ActiveBindingLabel { get; private set; } = "Ctrl+Alt+Space";
    public string? ConflictMessage { get; private set; }

    public GlobalHotkeyService()
    {
        var parameters = new HwndSourceParameters("PersonalPcAgentHotkeySink")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);
    }

    public bool TryRegisterDefault()
    {
        (uint Modifiers, uint Vk, string Label)[] candidates =
        [
            (NativeMethods.ModControl | NativeMethods.ModAlt | NativeMethods.ModNoRepeat, NativeMethods.VkSpace, "Ctrl+Alt+Space"),
            (NativeMethods.ModControl | NativeMethods.ModShift | NativeMethods.ModNoRepeat, NativeMethods.VkSpace, "Ctrl+Shift+Space"),
            (NativeMethods.ModAlt | NativeMethods.ModShift | NativeMethods.ModNoRepeat, NativeMethods.VkSpace, "Alt+Shift+Space"),
            (NativeMethods.ModControl | NativeMethods.ModAlt | NativeMethods.ModNoRepeat, 0x4B, "Ctrl+Alt+K")
        ];

        foreach (var (mods, vk, label) in candidates)
        {
            if (TryRegister(mods, vk, label))
            {
                return true;
            }
        }

        return false;
    }

    public bool TryRegister(uint modifiers, uint virtualKey, string label)
    {
        Unregister();
        ActiveBindingLabel = label;

        if (NativeMethods.RegisterHotKey(_hwndSource.Handle, HotkeyId, modifiers, virtualKey))
        {
            _registered = true;
            ConflictMessage = null;
            return true;
        }

        var error = Marshal.GetLastWin32Error();
        _registered = false;
        ConflictMessage = $"Global hotkey '{label}' could not be registered (Win32 error {error}). Another application may already claim it; use the tray icon to summon.";
        return false;
    }

    public void Unregister()
    {
        if (_registered)
        {
            NativeMethods.UnregisterHotKey(_hwndSource.Handle, HotkeyId);
            _registered = false;
        }
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == NativeMethods.WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            HotkeyPressed?.Invoke(this, EventArgs.Empty);
        }

        return nint.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Unregister();
        _hwndSource.RemoveHook(WndProc);
        _hwndSource.Dispose();
    }
}
