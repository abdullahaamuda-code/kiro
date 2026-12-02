using PersonalPcAgent.Core.Tools;

namespace PersonalPcAgent.Core.Models;

/// <summary>
/// User-configurable execution permission posture controlling how local actions are gated.
/// </summary>
public enum ExecutionPermissionMode
{
    AskEverything,
    AutoReadAskWrite,
    AutonomousApproved
}

/// <summary>
/// Structured progress update emitted during tool loops and persisted task execution.
/// </summary>
public sealed record TaskProgressUpdate(
    string TaskId,
    string OperationId,
    int StepIndex,
    int TotalSteps,
    string Phase,
    string ShortLabel,
    string? TargetDetail = null,
    bool IsCompleted = false,
    bool IsError = false);

/// <summary>
/// Async confirmation request raised by the runtime when a policy-gated tool requires user approval.
/// </summary>
public sealed record ApprovalRequest(
    string ApprovalId,
    string ToolName,
    string Title,
    string TargetScope,
    ToolPermissionClass RiskLevel,
    bool CanApproveForSession,
    string? Reason = null,
    string? SessionId = null,
    string? TaskId = null,
    string? OperationId = null,
    string? SuggestedGrantProfile = null);

/// <summary>
/// User or session-scoped resolution for an outstanding <see cref="ApprovalRequest"/>.
/// </summary>
public sealed record ApprovalDecision(
    string ApprovalId,
    bool Approved,
    bool AllowForSession = false,
    string? GrantedScopeProfile = null);

/// <summary>
/// Bounded PNG thumbnail preview produced exclusively on explicit user/tool capture requests.
/// </summary>
public sealed record CaptureAttachmentPreview(
    string AttachmentId,
    string WindowTitle,
    byte[] ThumbnailPng,
    DateTimeOffset CapturedAtUtc);
