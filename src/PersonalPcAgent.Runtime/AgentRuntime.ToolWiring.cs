using System.Text.Json;
using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Core.States;
using PersonalPcAgent.Core.Tools;
using PersonalPcAgent.Providers;

namespace PersonalPcAgent.Runtime;

public sealed partial class AgentRuntime
{
    private static readonly IReadOnlyDictionary<string, string> OpenAiToCanonicalToolMap =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["web_search"] = "web.search",
            ["web_fetch_page"] = "web.fetch_page",
            ["window_get_foreground"] = "window.get_foreground",
            ["window_list_visible"] = "window.list_visible",
            ["ui_inspect_active"] = "ui.inspect_active",
            ["screen_capture_screenshot"] = "screen.capture_screenshot",
            ["app_launch"] = "app.launch",
            ["fs_list_directory"] = "fs.list_directory",
            ["fs_read_file"] = "fs.read_file",
            ["fs_search"] = "fs.search",
            ["fs_create_file"] = "fs.create_file",
            ["fs_edit_file"] = "fs.edit_file",
            ["browser_navigate"] = "browser.navigate",
            ["browser_read_page"] = "browser.read_page",
            ["browser_click"] = "browser.click",
            ["browser_fill"] = "browser.fill",
            ["browser_screenshot"] = "browser.screenshot",
            ["process_run"] = "process.run",
            ["system_get_environment_summary"] = "system.get_environment_summary",
            ["memory_search_history"] = "memory.search_history",
            ["memory_get_session"] = "memory.get_session",
            ["memory_remember"] = "memory.remember"
        };

    private void HandleApprovalGateRequested(ApprovalRequest req)
    {
        if (StateMachine.CurrentState is AgentRuntimeState.Idle or AgentRuntimeState.Verifying)
        {
            StateMachine.TryTransition(AgentRuntimeState.Planning, $"Approval needed: {req.Title}", out _);
        }

        StateMachine.TryTransition(AgentRuntimeState.AwaitingApproval, $"Approval needed: {req.Title}", out _);
        StageStatusChanged?.Invoke(this, $"Approval needed: {req.Title}");
        TaskProgressChanged?.Invoke(this, new TaskProgressUpdate(
            req.TaskId ?? req.SessionId ?? "turn",
            req.OperationId ?? req.ApprovalId,
            0,
            0,
            "AwaitingApproval",
            req.Title,
            req.TargetScope));
        ApprovalRequested?.Invoke(this, req);
    }

    private void HandleApprovalGateResolved(ApprovalRequest req, ApprovalDecision? decision)
    {
        if (StateMachine.CurrentState != AgentRuntimeState.AwaitingApproval)
        {
            return;
        }

        if (decision?.Approved == true)
        {
            StateMachine.TryTransition(AgentRuntimeState.Executing, $"Approved '{req.ToolName}'.", out _);
            StageStatusChanged?.Invoke(this, $"Approved: {req.Title}");
        }
        else
        {
            StateMachine.TryTransition(AgentRuntimeState.Planning, $"Denied/cancelled '{req.ToolName}'.", out _);
        }
    }

    private void OnScreenCaptured(ScreenCaptureResult capture)
    {
        _latestFullCapture = capture;
        OnCapturePreviewCaptured(new CaptureAttachmentPreview(
            capture.AttachmentId,
            capture.WindowTitle,
            capture.ThumbnailPng,
            capture.CapturedAtUtc));
    }

    private void OnCapturePreviewCaptured(CaptureAttachmentPreview preview)
    {
        LatestCapturePreview = preview;
        CapturePreviewCaptured?.Invoke(this, preview);
    }

    private static string? MapOpenAiToolName(string fnName) =>
        OpenAiToCanonicalToolMap.TryGetValue(fnName, out var canonical) ? canonical : null;

    private static List<OpenAiToolSpec> BuildOpenAiToolSpecs() =>
    [
        new("web_search", "Search the public web for facts, docs, or news.", new
        {
            type = "object",
            properties = new
            {
                query = new { type = "string" },
                maxResults = new { type = "integer" }
            },
            required = new[] { "query" }
        }),
        new("web_fetch_page", "Read readable text from an http/https URL.", new
        {
            type = "object",
            properties = new { url = new { type = "string" } },
            required = new[] { "url" }
        }),
        new("window_get_foreground", "Inspect the active foreground window title and process.", new
        {
            type = "object",
            properties = new { }
        }),
        new("window_list_visible", "List visible desktop windows.", new
        {
            type = "object",
            properties = new { maxCount = new { type = "integer" } }
        }),
        new("ui_inspect_active", "Inspect the active foreground window's live UI controls, focused element, and browser address bar URL via Windows UI Automation.", new
        {
            type = "object",
            properties = new { maxElements = new { type = "integer" } }
        }),
        new("screen_capture_screenshot", "Explicit on-demand screenshot capture of active_window, active_monitor, or full_screen.", new
        {
            type = "object",
            properties = new { scope = new { type = "string" } }
        }),
        new("app_launch", "Launch an allowlisted app (e.g. notepad, calc, msedge, code).", new
        {
            type = "object",
            properties = new
            {
                app = new { type = "string" },
                arguments = new { type = "array", items = new { type = "string" } }
            },
            required = new[] { "app" }
        }),
        new("fs_list_directory", "List files inside an approved workspace root.", new
        {
            type = "object",
            properties = new
            {
                path = new { type = "string" },
                recursive = new { type = "boolean" },
                maxEntries = new { type = "integer" }
            }
        }),
        new("fs_read_file", "Read text from a file inside an approved workspace root.", new
        {
            type = "object",
            properties = new
            {
                path = new { type = "string" },
                startLine = new { type = "integer" },
                maxLines = new { type = "integer" }
            },
            required = new[] { "path" }
        }),
        new("fs_search", "Search filenames and text inside approved workspace roots.", new
        {
            type = "object",
            properties = new
            {
                query = new { type = "string" },
                path = new { type = "string" },
                isRegex = new { type = "boolean" },
                maxResults = new { type = "integer" }
            },
            required = new[] { "query" }
        }),
        new("fs_create_file", "Create a file in a ReadWrite workspace root (requires approval).", new
        {
            type = "object",
            properties = new
            {
                path = new { type = "string" },
                content = new { type = "string" },
                overwrite = new { type = "boolean" }
            },
            required = new[] { "path", "content" }
        }),
        new("fs_edit_file", "Edit a file in a ReadWrite workspace root (requires approval).", new
        {
            type = "object",
            properties = new
            {
                path = new { type = "string" },
                oldText = new { type = "string" },
                newText = new { type = "string" },
                expectedSha256 = new { type = "string" }
            },
            required = new[] { "path", "oldText", "newText" }
        }),
        new("browser_navigate", "Open an http/https URL in an isolated Playwright browser (supports headless background mode or visible headed window).", new
        {
            type = "object",
            properties = new
            {
                url = new { type = "string", description = "Target http or https URL." },
                headless = new { type = "boolean", description = "Set false to open a visible headed browser window when the user wants to watch, test visibly, or take over manually. Defaults to true for silent background browsing." }
            },
            required = new[] { "url" }
        }),
        new("browser_read_page", "Read current Playwright browser page text.", new
        {
            type = "object",
            properties = new { }
        }),
        new("browser_click", "Click a selector/button on active Playwright page (requires approval).", new
        {
            type = "object",
            properties = new { selector = new { type = "string" } },
            required = new[] { "selector" }
        }),
        new("browser_fill", "Fill an input field on active Playwright page (requires approval).", new
        {
            type = "object",
            properties = new
            {
                selector = new { type = "string" },
                value = new { type = "string" }
            },
            required = new[] { "selector", "value" }
        }),
        new("browser_screenshot", "Capture screenshot of active Playwright browser page.", new
        {
            type = "object",
            properties = new { }
        }),
        new("process_run", "Run allowlisted project command in an approved workspace root (requires approval).", new
        {
            type = "object",
            properties = new
            {
                command = new { type = "string" },
                workingDirectory = new { type = "string" },
                arguments = new { type = "array", items = new { type = "string" } }
            },
            required = new[] { "command", "workingDirectory" }
        }),
        new("system_get_environment_summary", "Read non-sensitive local OS/CPU/memory summary.", new
        {
            type = "object",
            properties = new { }
        }),
        new("memory_search_history", "Search across ALL past conversation transcripts and durable memories by keyword or topic.", new
        {
            type = "object",
            properties = new
            {
                query = new { type = "string", description = "Keywords, names, or topic to search across all past chats and memories." },
                limit = new { type = "integer", description = "Max transcript hits (1-15, default 8)." }
            },
            required = new[] { "query" }
        }),
        new("memory_get_session", "Load the full turn-by-turn messages of any past chat session using its sessionId or 8-char prefix.", new
        {
            type = "object",
            properties = new
            {
                sessionId = new { type = "string", description = "Session ID or 8-char short prefix from <session_index> or memory_search_history." },
                maxMessages = new { type = "integer", description = "Maximum messages to load (default 40)." }
            },
            required = new[] { "sessionId" }
        }),
        new("memory_remember", "Save an important preference, fact, or long-term detail into Durable Memories.", new
        {
            type = "object",
            properties = new
            {
                content = new { type = "string", description = "Concise factual statement or preference to remember." },
                category = new { type = "string", description = "Profile, Workspace, Episodic, Procedural, or Reference (default Profile)." }
            },
            required = new[] { "content" }
        })
    ];

    private static (string StageText, string ShortLabel, string? TargetDetail) DescribeToolProgress(string canonicalTool, JsonElement args)
    {
        var query = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("query", out var qEl) ? qEl.GetString() ?? "" : "";
        var url = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("url", out var uEl) ? uEl.GetString() ?? "" : "";
        var path = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("path", out var pEl) ? pEl.GetString() ?? "" : "";
        var app = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("app", out var aEl) ? aEl.GetString() ?? "" : "";
        var cmd = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("command", out var cEl) ? cEl.GetString() ?? "" : "";

        var fileName = string.IsNullOrWhiteSpace(path) ? "file" : Path.GetFileName(path);

        return canonicalTool switch
        {
            "web.search" => ($"Searching: {Clip(query, 42)}", $"Search web: {Clip(query, 28)}", query),
            "web.fetch_page" => ($"Reading: {FormatReadableUrl(url)}", $"Read page: {FormatReadableUrl(url)}", url),
            "screen.capture_screenshot" or "browser.screenshot" => ("Capturing...", "Capture screen", canonicalTool),
            "fs.list_directory" => ($"Reading: {fileName}", "List folder", string.IsNullOrEmpty(path) ? null : path),
            "fs.read_file" => ($"Reading: {fileName}", $"Read {Clip(fileName, 28)}", string.IsNullOrEmpty(path) ? null : path),
            "fs.search" => ($"Searching: {Clip(query, 32)}", $"Search files for '{Clip(query, 24)}'", string.IsNullOrEmpty(path) ? query : path),
            "fs.create_file" or "fs.edit_file" => ($"Editing: {fileName}", $"Edit {Clip(fileName, 28)}", string.IsNullOrEmpty(path) ? null : path),
            "window.get_foreground" or "window.list_visible" => ("Reading: active windows", "Check open windows", null),
            "ui.inspect_active" => ("Reading: active app UI", "Inspect active app", null),
            "browser.navigate" or "browser.read_page" => ($"Reading: {FormatReadableUrl(url)}", $"Browser: {FormatReadableUrl(url)}", url),
            "app.launch" => ($"Launching: {Clip(app, 32)}", $"Launch {Clip(app, 24)}", app),
            "process.run" => ($"Running: {Clip(cmd, 32)}", $"Run {Clip(cmd, 24)}", cmd),
            "memory.search_history" => ($"Recalling: {Clip(query, 32)}", $"Search past chats: {Clip(query, 24)}", query),
            "memory.get_session" => ("Reading: past conversation", "Load past chat session", null),
            "memory.remember" => ("Saving to memory...", "Save durable memory", null),
            _ => ($"Working: {canonicalTool}", canonicalTool, null)
        };
    }

    private static string GetPhaseName(string canonicalTool) =>
        canonicalTool switch
        {
            "web.search" or "memory.search_history" => "Searching",
            "web.fetch_page" or "fs.read_file" or "fs.list_directory" or "fs.search" or "browser.read_page" or "window.get_foreground" or "window.list_visible" or "ui.inspect_active" or "memory.get_session" => "Reading",
            "screen.capture_screenshot" or "browser.screenshot" => "Capturing",
            _ => "Executing"
        };

    private static Dictionary<string, JsonElement> ExtractToolArguments(string canonicalTool, JsonElement args)
    {
        var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (args.ValueKind != JsonValueKind.Object)
        {
            return dict;
        }

        foreach (var prop in args.EnumerateObject())
        {
            dict[prop.Name] = prop.Value.Clone();
        }

        if (canonicalTool == "web.search" && dict.TryGetValue("maxResults", out var mr) && mr.TryGetInt32(out var val))
        {
            dict["maxResults"] = JsonSerializer.SerializeToElement(Math.Clamp(val, 1, 5));
        }

        return dict;
    }

    private static string FormatToolResultForLlm(string canonicalTool, ToolExecutionResult res)
    {
        if (canonicalTool == "web.search")
        {
            return CompactSearchJsonForLlm(res);
        }

        if (canonicalTool == "web.fetch_page")
        {
            return CompactFetchJsonForLlm(res);
        }

        if (!res.Succeeded)
        {
            return JsonSerializer.Serialize(new
            {
                succeeded = false,
                errorCode = res.ErrorCode,
                error = res.ErrorMessage ?? res.Verification.Summary
            });
        }

        var output = res.OutputJson ?? "{}";
        var maxChars = canonicalTool == "fs.read_file" ? 10000 : 3500;
        return output.Length > maxChars ? output[..maxChars] + "..." : output;
    }

    private static string Clip(string text, int max) =>
        text.Length > max ? text[..max] + "..." : text;

    private sealed class DelegatingSearchProvider : IStructuredSearchProvider
    {
        private readonly Func<IStructuredSearchProvider> _accessor;
        public DelegatingSearchProvider(Func<IStructuredSearchProvider> accessor) => _accessor = accessor;
        public string ProviderId => _accessor().ProviderId;
        public Task<IReadOnlyList<string>> SearchAsync(string query, int maxResults, CancellationToken ct) =>
            _accessor().SearchAsync(query, maxResults, ct);
        public Task<IReadOnlyList<WebSearchResult>> SearchDetailedAsync(string query, int maxResults, CancellationToken ct) =>
            _accessor().SearchDetailedAsync(query, maxResults, ct);
    }

    private sealed class DelegatingWindowsAdapter : IWindowsAutomationAdapter
    {
        private readonly Func<IWindowsAutomationAdapter> _accessor;
        public DelegatingWindowsAdapter(Func<IWindowsAutomationAdapter> accessor) => _accessor = accessor;
        public ForegroundContextSnapshot? GetForegroundWindow() => _accessor().GetForegroundWindow();
        public IReadOnlyList<VisibleWindowInfo> ListVisibleWindows(int maxCount = 30) => _accessor().ListVisibleWindows(maxCount);
        public Task<AppLaunchResult> LaunchApplicationAsync(string app, IReadOnlyList<string> arguments, CancellationToken ct) =>
            _accessor().LaunchApplicationAsync(app, arguments, ct);
    }

    private sealed class DelegatingUiInspector : IUiAutomationInspector
    {
        private readonly Func<IUiAutomationInspector> _accessor;
        public DelegatingUiInspector(Func<IUiAutomationInspector> accessor) => _accessor = accessor;
        public Task<ActiveWindowUiSnapshot?> InspectActiveWindowAsync(int maxElements = 40, CancellationToken ct = default) =>
            _accessor().InspectActiveWindowAsync(maxElements, ct);
    }

    private sealed class DelegatingScreenAdapter : IScreenContextAdapter
    {
        private readonly Func<IScreenContextAdapter> _accessor;
        public DelegatingScreenAdapter(Func<IScreenContextAdapter> accessor) => _accessor = accessor;
        public Task<ScreenCaptureResult> CaptureAsync(string scope, CancellationToken ct) => _accessor().CaptureAsync(scope, ct);
    }

    private sealed class DelegatingBrowserAdapter : IBrowserAdapter
    {
        private readonly Func<IBrowserAdapter> _accessor;
        public DelegatingBrowserAdapter(Func<IBrowserAdapter> accessor) => _accessor = accessor;
        public Task<BrowserPageSnapshot> NavigateAsync(string url, bool headless = true, CancellationToken ct = default) => _accessor().NavigateAsync(url, headless, ct);
        public Task<BrowserPageSnapshot> ReadPageAsync(CancellationToken ct) => _accessor().ReadPageAsync(ct);
        public Task<BrowserActionResult> ClickAsync(string selectorOrText, CancellationToken ct) => _accessor().ClickAsync(selectorOrText, ct);
        public Task<BrowserActionResult> FillAsync(string selectorOrLabel, string value, CancellationToken ct) => _accessor().FillAsync(selectorOrLabel, value, ct);
        public Task<BrowserActionResult> CaptureScreenshotAsync(CancellationToken ct) => _accessor().CaptureScreenshotAsync(ct);
        public ValueTask DisposeAsync() => _accessor().DisposeAsync();
    }

    private sealed class DelegatingProcessAdapter : IProcessAdapter
    {
        private readonly Func<IProcessAdapter> _accessor;
        public DelegatingProcessAdapter(Func<IProcessAdapter> accessor) => _accessor = accessor;
        public Task<ProcessRunResult> RunAllowlistedCommandAsync(string command, IReadOnlyList<string> arguments, string workingDirectory, TimeSpan timeout, CancellationToken ct) =>
            _accessor().RunAllowlistedCommandAsync(command, arguments, workingDirectory, timeout, ct);
    }
}
