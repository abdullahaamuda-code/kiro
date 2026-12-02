using System.Text.Json;

namespace PersonalPcAgent.Core.Models;

public enum AgentTaskStatus
{
    Created,
    Planning,
    Ready,
    Running,
    Verifying,
    Completed,
    AwaitingApproval,
    Paused,
    CancelRequested,
    Cancelled,
    Failed,
    PartiallyCompleted,
    RecoveryRequired,
    UnknownOutcome
}

public enum TaskStepStatus
{
    Planned,
    Executing,
    Verifying,
    Completed,
    Failed,
    Cancelled,
    UnknownOutcome
}

public sealed record TaskRecord
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string OriginalInstruction { get; init; }
    public AgentTaskStatus Status { get; init; } = AgentTaskStatus.Created;
    public string? PrimaryWorkspaceId { get; init; }
    public IReadOnlyList<string> RelatedWorkspaceIds { get; init; } = [];
    public int PlanVersion { get; init; } = 1;
    public bool BackgroundCapable { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public required DateTimeOffset UpdatedAtUtc { get; init; }
    public string? CheckpointJson { get; init; }
    public string? OutcomeSummary { get; init; }
}

public sealed record TaskStep
{
    public required string Id { get; init; }
    public required string TaskId { get; init; }
    public int StepOrder { get; init; }
    public required string OperationId { get; init; }
    public required string ToolName { get; init; }
    public required string InputJson { get; init; }
    public TaskStepStatus Status { get; init; } = TaskStepStatus.Planned;
    public string RequiredPermission { get; init; } = string.Empty;
    public string? ApprovalState { get; init; }
    public string? ResultJson { get; init; }
    public string? VerificationResult { get; init; }
    public DateTimeOffset? StartedAtUtc { get; init; }
    public DateTimeOffset? CompletedAtUtc { get; init; }
}

public sealed record TaskPlanStepSpec(
    string Title,
    string ToolName,
    IReadOnlyDictionary<string, JsonElement> Arguments,
    bool ContinueOnError = false);

public sealed record TaskPlan(
    string TaskId,
    string Title,
    string OriginalInstruction,
    string? PrimaryWorkspaceId,
    IReadOnlyList<TaskPlanStepSpec> Steps,
    bool BackgroundCapable = true);
