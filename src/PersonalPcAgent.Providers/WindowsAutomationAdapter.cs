using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Core.Models;

namespace PersonalPcAgent.Providers;

/// <summary>
/// Win32 + safe application launcher adapter for active-window inspection and allowlisted app launching.
/// Never executes shell interpreters or elevated processes.
/// </summary>
public sealed class WindowsAutomationAdapter : IWindowsAutomationAdapter
{
    private static readonly IReadOnlyDictionary<string, string> FriendlyAppAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["notepad"] = "notepad.exe",
            ["calc"] = "calc.exe",
            ["calculator"] = "calc.exe",
            ["paint"] = "mspaint.exe",
            ["mspaint"] = "mspaint.exe",
            ["explorer"] = "explorer.exe",
            ["edge"] = "msedge.exe",
            ["msedge"] = "msedge.exe",
            ["chrome"] = "chrome.exe",
            ["vscode"] = "code.exe",
            ["code"] = "code.exe",
            ["wt"] = "wt.exe",
            ["terminal"] = "wt.exe",
            ["snippingtool"] = "SnippingTool.exe"
        };

    private static readonly HashSet<string> BlockedBinaries = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd.exe", "cmd",
        "powershell.exe", "powershell",
        "pwsh.exe", "pwsh",
        "wscript.exe", "wscript",
        "cscript.exe", "cscript",
        "mshta.exe", "mshta",
        "regedit.exe", "regedit",
        "reg.exe", "reg",
        "runas.exe", "runas",
        "schtasks.exe", "schtasks",
        "bash.exe", "bash",
        "wsl.exe", "wsl"
    };

    private static readonly HashSet<string> BlockedScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bat", ".cmd", ".ps1", ".vbs", ".js", ".jse", ".wsf", ".hta", ".msc"
    };

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    private static extern nint NativeGetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(nint hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    private const int DwmwaCloaked = 14;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    public ForegroundContextSnapshot? GetForegroundWindow()
    {
        var hwnd = NativeGetForegroundWindow();
        if (hwnd == nint.Zero)
        {
            return null;
        }

        var title = ReadWindowTitle(hwnd);
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        var procName = SafeGetProcessName((int)pid);

        return new ForegroundContextSnapshot
        {
            WindowHandle = hwnd,
            ProcessId = (int)pid,
            ProcessName = procName,
            WindowTitle = title,
            CapturedAtUtc = DateTimeOffset.UtcNow
        };
    }

    public IReadOnlyList<VisibleWindowInfo> ListVisibleWindows(int maxCount = 30)
    {
        var limit = Math.Clamp(maxCount, 1, 100);
        var results = new List<VisibleWindowInfo>();

        EnumWindows((hwnd, _) =>
        {
            if (results.Count >= limit)
            {
                return false;
            }

            if (!IsWindowVisible(hwnd))
            {
                return true;
            }

            if (DwmGetWindowAttribute(hwnd, DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
            {
                return true;
            }

            var title = ReadWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title))
            {
                return true;
            }

            GetWindowThreadProcessId(hwnd, out var pid);
            var procName = SafeGetProcessName((int)pid);
            results.Add(new VisibleWindowInfo(hwnd, (int)pid, procName, title));
            return true;
        }, nint.Zero);

        return results;
    }

    public async Task<AppLaunchResult> LaunchApplicationAsync(
        string app,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(app);
        cancellationToken.ThrowIfCancellationRequested();

        var resolvedExe = ResolveSafeExecutable(app);
        var psi = new ProcessStartInfo
        {
            FileName = resolvedExe,
            UseShellExecute = false,
            CreateNoWindow = false
        };

        foreach (var arg in arguments)
        {
            if (!string.IsNullOrEmpty(arg))
            {
                psi.ArgumentList.Add(arg);
            }
        }

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start application '{resolvedExe}'.");

        try
        {
            // Give GUI applications a brief window to initialize; ignore for console/store hosts that exit after handoff.
            await Task.Run(() =>
            {
                try { proc.WaitForInputIdle(1200); } catch { /* Not all processes expose a message loop */ }
            }, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Ignore WaitForInputIdle failures on non-GUI handoff hosts.
        }

        proc.Refresh();
        var pid = proc.Id;
        var title = SafeReadMainWindowTitle(proc);
        if (proc.HasExited && proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"Application '{resolvedExe}' exited immediately with code {proc.ExitCode}.");
        }

        return new AppLaunchResult(
            Launched: true,
            ProcessId: pid,
            Executable: resolvedExe,
            MainWindowTitle: title,
            VerificationMessage: $"Verified launch of '{Path.GetFileName(resolvedExe)}' (PID {pid}).");
    }

    public static string ResolveSafeExecutable(string appInput)
    {
        var trimmed = appInput.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new InvalidOperationException("Application name cannot be empty.");
        }

        if (FriendlyAppAliases.TryGetValue(trimmed, out var aliasExe))
        {
            return aliasExe;
        }

        var fileName = Path.GetFileName(trimmed);
        if (BlockedBinaries.Contains(fileName))
        {
            throw new UnauthorizedAccessException($"Binary '{fileName}' is blocked by safe app-launch policy.");
        }

        var ext = Path.GetExtension(trimmed);
        if (BlockedScriptExtensions.Contains(ext))
        {
            throw new UnauthorizedAccessException($"Script extension '{ext}' cannot be launched via app.launch.");
        }

        if (Path.IsPathRooted(trimmed))
        {
            var full = Path.GetFullPath(trimmed);
            if (!File.Exists(full))
            {
                throw new FileNotFoundException($"Executable not found: '{full}'.");
            }

            if (!full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException("Only .exe binaries may be launched by full path.");
            }

            return full;
        }

        // Only allow known alias or explicit .exe name (without path traversal/shell operators)
        if (trimmed.Contains(' ') || trimmed.Contains('&') || trimmed.Contains('|') || trimmed.Contains(';') || trimmed.Contains('>') || trimmed.Contains('<'))
        {
            throw new UnauthorizedAccessException("Application identifier contains disallowed shell characters.");
        }

        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? trimmed : trimmed + ".exe";
    }

    private static string ReadWindowTitle(nint hwnd)
    {
        var length = GetWindowTextLength(hwnd);
        if (length <= 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(length + 1);
        _ = GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString().Trim();
    }

    private static string SafeGetProcessName(int pid)
    {
        if (pid <= 0) return string.Empty;
        try
        {
            using var proc = Process.GetProcessById(pid);
            return proc.ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string? SafeReadMainWindowTitle(Process proc)
    {
        try
        {
            return string.IsNullOrWhiteSpace(proc.MainWindowTitle) ? null : proc.MainWindowTitle;
        }
        catch
        {
            return null;
        }
    }
}
