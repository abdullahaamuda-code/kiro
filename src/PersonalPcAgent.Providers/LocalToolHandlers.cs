using System.Text.Json;
using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Core.Tools;

namespace PersonalPcAgent.Providers;

public sealed class WindowGetForegroundToolHandler : IToolHandler
{
    private readonly IWindowsAutomationAdapter _adapter;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "window.get_foreground",
        Version = "1.0.0",
        Purpose = "Inspect the active foreground window title, process name, and PID.",
        InputParameters = [],
        OutputSchemaDescription = "JSON object with windowHandle, processId, processName, windowTitle, capturedAtUtc.",
        PermissionClass = ToolPermissionClass.ReadOnlyApprovedScope,
        SideEffectClass = ToolSideEffectClass.LocalReadOnly,
        Timeout = TimeSpan.FromSeconds(5),
        SupportsCancellation = true,
        IsIdempotent = true,
        VerificationMethod = "Assert foreground snapshot returned or desktop fallback noted.",
        Maturity = ToolMaturity.Supported
    };

    public WindowGetForegroundToolHandler(IWindowsAutomationAdapter adapter) => _adapter = adapter;

    public Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snap = _adapter.GetForegroundWindow();
        if (snap is null)
        {
            return Task.FromResult(new ToolExecutionResult
            {
                OperationId = request.OperationId,
                ToolName = Definition.Name,
                Succeeded = true,
                OutputJson = JsonSerializer.Serialize(new { hasForegroundWindow = false, windowTitle = string.Empty, processName = string.Empty }),
                Verification = new VerificationOutcome(true, "No foreground window handle active right now.")
            });
        }

        return Task.FromResult(new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = true,
            OutputJson = JsonSerializer.Serialize(new
            {
                hasForegroundWindow = true,
                windowHandle = snap.WindowHandle.ToInt64(),
                snap.ProcessId,
                snap.ProcessName,
                snap.WindowTitle,
                snap.CapturedAtUtc
            }),
            Verification = new VerificationOutcome(true, $"Inspected foreground window '{snap.WindowTitle}' ({snap.ProcessName}).")
        });
    }
}

public sealed class WindowListVisibleToolHandler : IToolHandler
{
    private readonly IWindowsAutomationAdapter _adapter;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "window.list_visible",
        Version = "1.0.0",
        Purpose = "List visible top-level windows in the current user session.",
        InputParameters =
        [
            new ToolParameterSpec("maxCount", "integer", false, "Maximum number of windows to return (1-50).")
        ],
        OutputSchemaDescription = "JSON array of visible windows (processId, processName, windowTitle).",
        PermissionClass = ToolPermissionClass.ReadOnlyApprovedScope,
        SideEffectClass = ToolSideEffectClass.LocalReadOnly,
        Timeout = TimeSpan.FromSeconds(5),
        SupportsCancellation = true,
        IsIdempotent = true,
        VerificationMethod = "Assert visible windows enumeration completed.",
        Maturity = ToolMaturity.Supported
    };

    public WindowListVisibleToolHandler(IWindowsAutomationAdapter adapter) => _adapter = adapter;

    public Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var max = request.Arguments.TryGetValue("maxCount", out var mEl) && mEl.TryGetInt32(out var mv) ? Math.Clamp(mv, 1, 50) : 25;
        var windows = _adapter.ListVisibleWindows(max);
        return Task.FromResult(new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = true,
            OutputJson = JsonSerializer.Serialize(windows.Select(w => new { w.ProcessId, w.ProcessName, w.WindowTitle })),
            Verification = new VerificationOutcome(true, $"Enumerated {windows.Count} visible window(s).")
        });
    }
}

public sealed class ScreenCaptureToolHandler : IToolHandler
{
    private readonly IScreenContextAdapter _adapter;
    private readonly Action<ScreenCaptureResult>? _onCaptured;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "screen.capture_screenshot",
        Version = "1.0.0",
        Purpose = "Explicit on-demand capture of the active window, active monitor, or full desktop as PNG.",
        InputParameters =
        [
            new ToolParameterSpec("scope", "string", false, "Capture scope: 'active_window' (default), 'active_monitor', or 'full_screen'.")
        ],
        OutputSchemaDescription = "JSON metadata with attachmentId, windowTitle, width, height, capturedAtUtc.",
        PermissionClass = ToolPermissionClass.LowRiskLocalAction,
        SideEffectClass = ToolSideEffectClass.LocalReadOnly,
        Timeout = TimeSpan.FromSeconds(10),
        SupportsCancellation = true,
        IsIdempotent = true,
        VerificationMethod = "Assert valid PNG signature and non-empty thumbnail bytes.",
        Maturity = ToolMaturity.Supported
    };

    public ScreenCaptureToolHandler(IScreenContextAdapter adapter, Action<ScreenCaptureResult>? onCaptured = null)
    {
        _adapter = adapter;
        _onCaptured = onCaptured;
    }

    public async Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        var scope = request.Arguments.TryGetValue("scope", out var sEl) && sEl.ValueKind == JsonValueKind.String
            ? sEl.GetString() ?? "active_window"
            : "active_window";

        var result = await _adapter.CaptureAsync(scope, cancellationToken);
        var validPng = result.FullPng.Length > 8 &&
                       result.FullPng[0] == 137 && result.FullPng[1] == 80 && result.FullPng[2] == 78 && result.FullPng[3] == 71;

        if (validPng)
        {
            _onCaptured?.Invoke(result);
        }

        return new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = validPng,
            OutputJson = JsonSerializer.Serialize(new
            {
                result.AttachmentId,
                result.WindowTitle,
                result.Width,
                result.Height,
                fullBytes = result.FullPng.Length,
                thumbnailBytes = result.ThumbnailPng.Length,
                result.CapturedAtUtc
            }),
            Verification = new VerificationOutcome(validPng, validPng
                ? $"Captured PNG screenshot of '{result.WindowTitle}' ({result.Width}x{result.Height})."
                : "Captured image failed PNG header verification.")
        };
    }
}

public sealed class UiInspectActiveToolHandler : IToolHandler
{
    private readonly IUiAutomationInspector _inspector;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "ui.inspect_active",
        Version = "1.0.0",
        Purpose = "Inspect the active foreground window's live UI Automation tree (app, title, browser URL, focused control, and numbered visible controls).",
        InputParameters =
        [
            new ToolParameterSpec("maxElements", "integer", false, "Maximum number of UI controls to return (1-60, default 40).")
        ],
        OutputSchemaDescription = "JSON object with windowHandle, processId, processName, windowTitle, addressBarUrl, focusedElement, and elements array.",
        PermissionClass = ToolPermissionClass.ReadOnlyApprovedScope,
        SideEffectClass = ToolSideEffectClass.LocalReadOnly,
        Timeout = TimeSpan.FromSeconds(5),
        SupportsCancellation = true,
        IsIdempotent = true,
        VerificationMethod = "Assert UI Automation snapshot completed cleanly.",
        Maturity = ToolMaturity.Supported
    };

    public UiInspectActiveToolHandler(IUiAutomationInspector inspector) => _inspector = inspector;

    public async Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        var maxElements = request.Arguments.TryGetValue("maxElements", out var mEl) && mEl.TryGetInt32(out var mv)
            ? Math.Clamp(mv, 1, 60)
            : 40;

        var snapshot = await _inspector.InspectActiveWindowAsync(maxElements, cancellationToken);
        if (snapshot is null)
        {
            return new ToolExecutionResult
            {
                OperationId = request.OperationId,
                ToolName = Definition.Name,
                Succeeded = true,
                OutputJson = JsonSerializer.Serialize(new { hasForegroundWindow = false, elements = Array.Empty<object>() }),
                Verification = new VerificationOutcome(true, "No inspectable foreground UI window available right now.")
            };
        }

        return new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = true,
            OutputJson = JsonSerializer.Serialize(new
            {
                hasForegroundWindow = true,
                windowHandle = snapshot.WindowHandle.ToInt64(),
                snapshot.ProcessId,
                snapshot.ProcessName,
                snapshot.WindowTitle,
                snapshot.AddressBarUrl,
                snapshot.FocusedElement,
                snapshot.Elements,
                snapshot.CapturedAtUtc
            }),
            Verification = new VerificationOutcome(true, $"Inspected '{snapshot.WindowTitle}' ({snapshot.Elements.Count} UI control(s)).")
        };
    }
}

public sealed class AppLaunchToolHandler : IToolHandler
{
    private readonly IWindowsAutomationAdapter _adapter;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "app.launch",
        Version = "1.0.0",
        Purpose = "Safely launch an allowlisted desktop application without shell execution.",
        InputParameters =
        [
            new ToolParameterSpec("app", "string", true, "Application alias or executable name (e.g. 'notepad', 'calc', 'msedge', 'code')."),
            new ToolParameterSpec("arguments", "array", false, "Optional argument array (never shell-interpolated).")
        ],
        OutputSchemaDescription = "JSON object with launched, processId, executable, mainWindowTitle.",
        PermissionClass = ToolPermissionClass.LowRiskLocalAction,
        SideEffectClass = ToolSideEffectClass.LocalMutation,
        Timeout = TimeSpan.FromSeconds(10),
        SupportsCancellation = true,
        IsIdempotent = false,
        VerificationMethod = "Verify child process started with positive PID.",
        Maturity = ToolMaturity.Supported
    };

    public AppLaunchToolHandler(IWindowsAutomationAdapter adapter) => _adapter = adapter;

    public async Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        var app = request.Arguments["app"].GetString() ?? string.Empty;
        var args = new List<string>();
        if (request.Arguments.TryGetValue("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in argsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (!string.IsNullOrEmpty(s)) args.Add(s);
                }
            }
        }

        var res = await _adapter.LaunchApplicationAsync(app, args, cancellationToken);
        return new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = res.Launched,
            OutputJson = JsonSerializer.Serialize(res),
            Verification = new VerificationOutcome(res.Launched, res.VerificationMessage)
        };
    }
}

public sealed class BrowserNavigateToolHandler : IToolHandler
{
    private readonly IBrowserAdapter _browser;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "browser.navigate",
        Version = "1.0.0",
        Purpose = "Navigate the isolated Playwright browser context to an http/https URL and extract page text.",
        InputParameters =
        [
            new ToolParameterSpec("url", "string", true, "Target http or https URL."),
            new ToolParameterSpec("headless", "boolean", false, "Run headless in the background (true, default) or open a visible headed window (false) so the user can watch or interact.")
        ],
        OutputSchemaDescription = "JSON object with url, title, mode, retrievedAtUtc, and untrusted content envelope.",
        PermissionClass = ToolPermissionClass.LowRiskLocalAction,
        SideEffectClass = ToolSideEffectClass.LocalReadOnly,
        Timeout = TimeSpan.FromSeconds(25),
        SupportsCancellation = true,
        IsIdempotent = true,
        VerificationMethod = "Assert navigation succeeded with HTTP < 400 and non-empty URL.",
        Maturity = ToolMaturity.Supported
    };

    public BrowserNavigateToolHandler(IBrowserAdapter browser) => _browser = browser;

    public async Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        var url = request.Arguments["url"].GetString() ?? string.Empty;
        var headless = true;
        if (request.Arguments.TryGetValue("headless", out var headlessEl))
        {
            if (headlessEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                headless = headlessEl.GetBoolean();
            }
            else if (headlessEl.ValueKind == JsonValueKind.String && bool.TryParse(headlessEl.GetString(), out var parsed))
            {
                headless = parsed;
            }
        }

        var mode = headless ? "headless" : "headed";
        var snap = await _browser.NavigateAsync(url, headless, cancellationToken);
        return new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = true,
            OutputJson = JsonSerializer.Serialize(new { snap.Url, snap.Title, mode, snap.RetrievedAtUtc, content = snap.ContentEnvelope }),
            Verification = new VerificationOutcome(true, $"Navigated to '{snap.Url}' ({snap.Title}) [{mode}].")
        };
    }
}

public sealed class BrowserReadPageToolHandler : IToolHandler
{
    private readonly IBrowserAdapter _browser;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "browser.read_page",
        Version = "1.0.0",
        Purpose = "Read the currently open Playwright page content inside an untrusted boundary.",
        InputParameters = [],
        OutputSchemaDescription = "JSON object with url, title, and untrusted content envelope.",
        PermissionClass = ToolPermissionClass.ReadOnlyApprovedScope,
        SideEffectClass = ToolSideEffectClass.LocalReadOnly,
        Timeout = TimeSpan.FromSeconds(15),
        SupportsCancellation = true,
        IsIdempotent = true,
        VerificationMethod = "Assert active page returned untrusted content envelope.",
        Maturity = ToolMaturity.Supported
    };

    public BrowserReadPageToolHandler(IBrowserAdapter browser) => _browser = browser;

    public async Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        var snap = await _browser.ReadPageAsync(cancellationToken);
        return new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = true,
            OutputJson = JsonSerializer.Serialize(new { snap.Url, snap.Title, snap.RetrievedAtUtc, content = snap.ContentEnvelope }),
            Verification = new VerificationOutcome(true, $"Read page '{snap.Title}' ({snap.Url}).")
        };
    }
}

public sealed class BrowserClickToolHandler : IToolHandler
{
    private readonly IBrowserAdapter _browser;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "browser.click",
        Version = "1.0.0",
        Purpose = "Click a button, link, or selector on the active Playwright page (explicit confirmation required).",
        InputParameters =
        [
            new ToolParameterSpec("selector", "string", true, "CSS selector or accessible button/link name.")
        ],
        OutputSchemaDescription = "JSON object with succeeded, url, title, summary.",
        PermissionClass = ToolPermissionClass.ExternallyVisibleOrSensitive,
        SideEffectClass = ToolSideEffectClass.ExternalOrDestructive,
        Timeout = TimeSpan.FromSeconds(20),
        SupportsCancellation = true,
        IsIdempotent = false,
        VerificationMethod = "Verify click action completed and report resulting URL/title.",
        Maturity = ToolMaturity.Supported
    };

    public BrowserClickToolHandler(IBrowserAdapter browser) => _browser = browser;

    public async Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        var selector = request.Arguments["selector"].GetString() ?? string.Empty;
        var res = await _browser.ClickAsync(selector, cancellationToken);
        return new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = res.Succeeded,
            ErrorCode = res.ErrorCode,
            OutputJson = JsonSerializer.Serialize(new { res.Url, res.Title, res.Summary }),
            Verification = new VerificationOutcome(res.Succeeded, res.Summary)
        };
    }
}

public sealed class BrowserFillToolHandler : IToolHandler
{
    private readonly IBrowserAdapter _browser;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "browser.fill",
        Version = "1.0.0",
        Purpose = "Fill an input field on the active Playwright page (approval-gated).",
        InputParameters =
        [
            new ToolParameterSpec("selector", "string", true, "CSS selector or accessible field label."),
            new ToolParameterSpec("value", "string", true, "Text value to fill.")
        ],
        OutputSchemaDescription = "JSON object with succeeded, url, title, summary.",
        PermissionClass = ToolPermissionClass.ReversibleLocalMutation,
        SideEffectClass = ToolSideEffectClass.LocalMutation,
        Timeout = TimeSpan.FromSeconds(20),
        SupportsCancellation = true,
        IsIdempotent = false,
        VerificationMethod = "Read input value after fill to confirm match.",
        Maturity = ToolMaturity.Supported
    };

    public BrowserFillToolHandler(IBrowserAdapter browser) => _browser = browser;

    public async Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        var selector = request.Arguments["selector"].GetString() ?? string.Empty;
        var value = request.Arguments["value"].GetString() ?? string.Empty;
        var res = await _browser.FillAsync(selector, value, cancellationToken);
        return new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = res.Succeeded,
            ErrorCode = res.ErrorCode,
            OutputJson = JsonSerializer.Serialize(new { res.Url, res.Title, res.Summary }),
            Verification = new VerificationOutcome(res.Succeeded, res.Summary)
        };
    }
}

public sealed class BrowserScreenshotToolHandler : IToolHandler
{
    private readonly IBrowserAdapter _browser;
    private readonly Action<CaptureAttachmentPreview>? _onCaptured;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "browser.screenshot",
        Version = "1.0.0",
        Purpose = "Capture an explicit screenshot of the active Playwright browser page.",
        InputParameters = [],
        OutputSchemaDescription = "JSON metadata with attachmentId, url, title, byteCount.",
        PermissionClass = ToolPermissionClass.LowRiskLocalAction,
        SideEffectClass = ToolSideEffectClass.LocalReadOnly,
        Timeout = TimeSpan.FromSeconds(15),
        SupportsCancellation = true,
        IsIdempotent = true,
        VerificationMethod = "Assert valid PNG bytes returned.",
        Maturity = ToolMaturity.Supported
    };

    public BrowserScreenshotToolHandler(IBrowserAdapter browser, Action<CaptureAttachmentPreview>? onCaptured = null)
    {
        _browser = browser;
        _onCaptured = onCaptured;
    }

    public async Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        var res = await _browser.CaptureScreenshotAsync(cancellationToken);
        var png = res.ScreenshotPng ?? [];
        var ok = res.Succeeded && png.Length > 8;
        var attachmentId = Guid.NewGuid().ToString("N");
        if (ok)
        {
            _onCaptured?.Invoke(new CaptureAttachmentPreview(
                attachmentId,
                string.IsNullOrWhiteSpace(res.Title) ? res.Url : res.Title,
                png,
                DateTimeOffset.UtcNow));
        }

        return new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = ok,
            OutputJson = JsonSerializer.Serialize(new { attachmentId, res.Url, res.Title, byteCount = png.Length }),
            Verification = new VerificationOutcome(ok, res.Summary)
        };
    }
}

public sealed class ProcessRunToolHandler : IToolHandler
{
    private readonly IProcessAdapter _adapter;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "process.run",
        Version = "1.0.0",
        Purpose = "Run an allowlisted project command (dotnet, git, node, npm, python, pytest) inside an approved workspace root (approval-gated).",
        InputParameters =
        [
            new ToolParameterSpec("command", "string", true, "Allowlisted executable name (dotnet, git, node, npm, python, pytest)."),
            new ToolParameterSpec("workingDirectory", "string", true, "Working directory inside an approved workspace root."),
            new ToolParameterSpec("arguments", "array", false, "Argument list (never shell-interpolated).")
        ],
        OutputSchemaDescription = "JSON object with exitCode, stdout, stderr, timedOut, elapsedMs.",
        PermissionClass = ToolPermissionClass.ReversibleLocalMutation,
        SideEffectClass = ToolSideEffectClass.LocalMutation,
        Timeout = TimeSpan.FromSeconds(30),
        SupportsCancellation = true,
        IsIdempotent = false,
        VerificationMethod = "Capture exit code, bounded redacted stdout/stderr, and elapsed time.",
        Maturity = ToolMaturity.Supported
    };

    public ProcessRunToolHandler(IProcessAdapter adapter) => _adapter = adapter;

    public async Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        var command = request.Arguments["command"].GetString() ?? string.Empty;
        var workingDir = request.Arguments["workingDirectory"].GetString() ?? string.Empty;

        var args = new List<string>();
        if (request.Arguments.TryGetValue("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in argsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (!string.IsNullOrEmpty(s)) args.Add(s);
                }
            }
        }

        var res = await _adapter.RunAllowlistedCommandAsync(command, args, workingDir, Definition.Timeout, cancellationToken);
        var ok = !res.TimedOut && res.ExitCode == 0;
        return new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = ok,
            ErrorCode = res.TimedOut ? "TIMEOUT" : (ok ? null : "NONZERO_EXIT"),
            ErrorMessage = res.TimedOut ? "Process timed out." : (ok ? null : $"Command exited with code {res.ExitCode}."),
            OutputJson = JsonSerializer.Serialize(res),
            Verification = new VerificationOutcome(ok, $"Command '{command}' finished with exit code {res.ExitCode} in {res.ElapsedMs}ms.")
        };
    }
}
