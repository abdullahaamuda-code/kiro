using PersonalPcAgent.Core.Models;

namespace PersonalPcAgent.Core.Interfaces;

public interface IApprovalGate
{
    Task<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken);
}

public sealed record VisibleWindowInfo(
    nint WindowHandle,
    int ProcessId,
    string ProcessName,
    string WindowTitle);

public sealed record AppLaunchResult(
    bool Launched,
    int ProcessId,
    string Executable,
    string? MainWindowTitle,
    string VerificationMessage);

public interface IWindowsAutomationAdapter
{
    ForegroundContextSnapshot? GetForegroundWindow();
    IReadOnlyList<VisibleWindowInfo> ListVisibleWindows(int maxCount = 30);
    Task<AppLaunchResult> LaunchApplicationAsync(string app, IReadOnlyList<string> arguments, CancellationToken cancellationToken);
}

public sealed record ScreenCaptureResult(
    string AttachmentId,
    string WindowTitle,
    int Width,
    int Height,
    byte[] FullPng,
    byte[] ThumbnailPng,
    DateTimeOffset CapturedAtUtc);

public interface IScreenContextAdapter
{
    Task<ScreenCaptureResult> CaptureAsync(string scope, CancellationToken cancellationToken);
}

public sealed record BrowserPageSnapshot(
    string Url,
    string Title,
    string ContentEnvelope,
    DateTimeOffset RetrievedAtUtc);

public sealed record BrowserActionResult(
    bool Succeeded,
    string Url,
    string Title,
    string Summary,
    byte[]? ScreenshotPng = null,
    string? ErrorCode = null);

public interface IBrowserAdapter : IAsyncDisposable
{
    Task<BrowserPageSnapshot> NavigateAsync(string url, bool headless = true, CancellationToken cancellationToken = default);
    Task<BrowserPageSnapshot> ReadPageAsync(CancellationToken cancellationToken);
    Task<BrowserActionResult> ClickAsync(string selectorOrText, CancellationToken cancellationToken);
    Task<BrowserActionResult> FillAsync(string selectorOrLabel, string value, CancellationToken cancellationToken);
    Task<BrowserActionResult> CaptureScreenshotAsync(CancellationToken cancellationToken);
}

public sealed record ProcessRunResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    bool TimedOut,
    long ElapsedMs);

public interface IProcessAdapter
{
    Task<ProcessRunResult> RunAllowlistedCommandAsync(
        string command,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken);
}

public interface ITaskOrchestrator
{
    Task<TaskRecord> StartTaskPlanAsync(TaskPlan plan, string sessionId, CancellationToken cancellationToken = default);
    Task<TaskRecord?> PauseTaskAsync(string taskId, CancellationToken cancellationToken = default);
    Task<TaskRecord?> ResumeTaskAsync(string taskId, string sessionId, CancellationToken cancellationToken = default);
    Task<TaskRecord?> CancelTaskAsync(string taskId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TaskRecord>> ReconcileInterruptedTasksOnStartupAsync(CancellationToken cancellationToken = default);
}

public sealed record UiElementSnapshot(
    int Id,
    string ControlType,
    string Name,
    string? AutomationId,
    string? ValuePreview,
    int X,
    int Y,
    int Width,
    int Height,
    bool IsEnabled);

public sealed record ActiveWindowUiSnapshot(
    nint WindowHandle,
    int ProcessId,
    string ProcessName,
    string WindowTitle,
    string? AddressBarUrl,
    UiElementSnapshot? FocusedElement,
    IReadOnlyList<UiElementSnapshot> Elements,
    DateTimeOffset CapturedAtUtc);

public interface IUiAutomationInspector
{
    Task<ActiveWindowUiSnapshot?> InspectActiveWindowAsync(int maxElements = 40, CancellationToken cancellationToken = default);
}
