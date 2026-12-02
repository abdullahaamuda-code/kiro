using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Security;

namespace PersonalPcAgent.Providers;

/// <summary>
/// Bounded, secret-safe Windows UI Automation (UIA) inspector for active-window grounding.
/// Skips password controls, redacts extracted text values, and caps node traversal so hung apps cannot stall the runtime.
/// </summary>
public sealed class WindowsUiAutomationInspector : IUiAutomationInspector
{
    private const int MaxVisitedNodes = 250;
    private static readonly TimeSpan InspectionTimeout = TimeSpan.FromMilliseconds(2500);

    private static readonly HashSet<string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedge", "chrome", "firefox", "brave", "opera", "vivaldi"
    };

    private static readonly HashSet<string> SupportedControlTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button", "Edit", "TabItem", "MenuItem", "Hyperlink",
        "CheckBox", "ComboBox", "ListItem", "RadioButton", "Text"
    };

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(nint hWnd);

    public async Task<ActiveWindowUiSnapshot?> InspectActiveWindowAsync(int maxElements = 40, CancellationToken cancellationToken = default)
    {
        var limit = Math.Clamp(maxElements, 1, 60);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(InspectionTimeout);
        var linkedToken = timeoutCts.Token;

        var task = Task.Run(() => InspectInternal(limit, linkedToken), linkedToken);
        try
        {
            return await task.WaitAsync(InspectionTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static ActiveWindowUiSnapshot? InspectInternal(int maxElements, CancellationToken cancellationToken)
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == nint.Zero)
        {
            return null;
        }

        _ = GetWindowThreadProcessId(hwnd, out var pid);
        var processName = SafeGetProcessName((int)pid);
        var windowTitle = ReadWindowTitle(hwnd);

        AutomationElement root;
        try
        {
            root = AutomationElement.FromHandle(hwnd);
        }
        catch
        {
            return null;
        }

        if (root is null)
        {
            return null;
        }

        var isBrowser = BrowserProcesses.Contains(processName);
        string? addressBarUrl = null;
        var elements = new List<UiElementSnapshot>(maxElements);
        var nextId = 1;

        UiElementSnapshot? focusedSnapshot = null;
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is not null && !IsPasswordElement(focused))
            {
                focusedSnapshot = TryCreateSnapshot(focused, id: 0, out _);
            }
        }
        catch
        {
            // Focused element can vanish mid-switch.
        }

        var queue = new Queue<AutomationElement>();
        queue.Enqueue(root);
        var visited = 0;

        while (queue.Count > 0 && visited < MaxVisitedNodes && elements.Count < maxElements)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = queue.Dequeue();
            visited++;

            if (visited > 1)
            {
                try
                {
                    if (IsPasswordElement(current))
                    {
                        continue;
                    }

                    var snap = TryCreateSnapshot(current, nextId, out var controlTypeShort);
                    if (snap is not null)
                    {
                        if (isBrowser && addressBarUrl is null &&
                            string.Equals(controlTypeShort, "Edit", StringComparison.OrdinalIgnoreCase) &&
                            IsBrowserAddressBar(snap) &&
                            !string.IsNullOrWhiteSpace(snap.ValuePreview))
                        {
                            addressBarUrl = snap.ValuePreview;
                        }

                        if (SupportedControlTypes.Contains(controlTypeShort))
                        {
                            elements.Add(snap);
                            nextId++;
                        }
                    }
                }
                catch
                {
                    // Skip stale or disconnected UIA nodes cleanly.
                }
            }

            try
            {
                var child = TreeWalker.ControlViewWalker.GetFirstChild(current);
                while (child is not null && queue.Count + visited < MaxVisitedNodes * 2)
                {
                    queue.Enqueue(child);
                    child = TreeWalker.ControlViewWalker.GetNextSibling(child);
                }
            }
            catch
            {
                // Tree structure changed during walk; continue with remaining nodes.
            }
        }

        return new ActiveWindowUiSnapshot(
            WindowHandle: hwnd,
            ProcessId: (int)pid,
            ProcessName: processName,
            WindowTitle: windowTitle,
            AddressBarUrl: addressBarUrl,
            FocusedElement: focusedSnapshot,
            Elements: elements,
            CapturedAtUtc: DateTimeOffset.UtcNow);
    }

    private static UiElementSnapshot? TryCreateSnapshot(AutomationElement element, int id, out string controlTypeShort)
    {
        controlTypeShort = string.Empty;
        var current = element.Current;
        if (current.IsOffscreen)
        {
            return null;
        }

        var rect = current.BoundingRectangle;
        if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0 || double.IsInfinity(rect.Width) || double.IsInfinity(rect.Height))
        {
            return null;
        }

        controlTypeShort = current.ControlType?.ProgrammaticName ?? string.Empty;
        if (controlTypeShort.StartsWith("ControlType.", StringComparison.Ordinal))
        {
            controlTypeShort = controlTypeShort["ControlType.".Length..];
        }

        var name = SanitizePreview(current.Name);
        var autoId = string.IsNullOrWhiteSpace(current.AutomationId) ? null : SanitizePreview(current.AutomationId);
        var value = TryReadValuePreview(element);

        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(autoId))
        {
            return null;
        }

        return new UiElementSnapshot(
            Id: id,
            ControlType: controlTypeShort,
            Name: name,
            AutomationId: autoId,
            ValuePreview: value,
            X: (int)Math.Round(rect.X),
            Y: (int)Math.Round(rect.Y),
            Width: (int)Math.Round(rect.Width),
            Height: (int)Math.Round(rect.Height),
            IsEnabled: current.IsEnabled);
    }

    private static bool IsPasswordElement(AutomationElement element)
    {
        try
        {
            return element.Current.IsPassword;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsBrowserAddressBar(UiElementSnapshot snap)
    {
        return snap.Name.Contains("Address", StringComparison.OrdinalIgnoreCase) ||
               snap.Name.Contains("Search or enter", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(snap.AutomationId, "urlbar-input", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryReadValuePreview(AutomationElement element)
    {
        try
        {
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var patternObj) && patternObj is ValuePattern vp)
            {
                var raw = vp.Current.Value;
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    return SanitizePreview(raw);
                }
            }
        }
        catch
        {
            // Not all controls expose ValuePattern cleanly.
        }

        return null;
    }

    private static string SanitizePreview(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var redacted = SensitiveDataRedactor.Redact(raw.Trim());
        return redacted.Length > 160 ? redacted[..160] + "..." : redacted;
    }

    private static string ReadWindowTitle(nint hwnd)
    {
        var len = GetWindowTextLength(hwnd);
        if (len <= 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(len + 1);
        _ = GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString().Trim();
    }

    private static string SafeGetProcessName(int pid)
    {
        if (pid <= 0)
        {
            return string.Empty;
        }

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
}
