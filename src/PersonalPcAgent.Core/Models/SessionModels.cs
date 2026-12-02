namespace PersonalPcAgent.Core.Models;

public enum InteractionMode
{
    Ask,
    Do,
    Work
}

public enum SessionStatus
{
    Created,
    Active,
    Checkpointing,
    Closed,
    Interrupted,
    RecoveryRequired,
    CheckpointFailed
}

public sealed record InteractionSession
{
    public required string Id { get; init; }
    public required DateTimeOffset StartedAtUtc { get; init; }
    public DateTimeOffset? EndedAtUtc { get; init; }
    public SessionStatus Status { get; init; } = SessionStatus.Created;
    public InteractionMode Mode { get; init; } = InteractionMode.Ask;
    public string? PrimaryWorkspaceId { get; init; }
    public string? PinnedWorkspaceId { get; init; }
    public string? SummaryId { get; init; }
    public int RetentionDays { get; init; } = 30;
}

public sealed record SessionEvent
{
    public required string Id { get; init; }
    public required string SessionId { get; init; }
    public required DateTimeOffset TimestampUtc { get; init; }
    public required string EventType { get; init; }
    public required string Source { get; init; }
    public string? WorkspaceId { get; init; }
    public required string RedactedPayloadJson { get; init; }
}

public sealed record SessionSummary
{
    public required string Id { get; init; }
    public required string SessionId { get; init; }
    public required string SummaryText { get; init; }
    public IReadOnlyList<string> AssociatedWorkspaceIds { get; init; } = [];
    public IReadOnlyList<string> ReferencedTaskIds { get; init; } = [];
    public required DateTimeOffset CreatedAtUtc { get; init; }
}
