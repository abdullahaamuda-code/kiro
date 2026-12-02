namespace PersonalPcAgent.Core.Models;

public enum MemoryCategory
{
    Profile,
    Workspace,
    Episodic,
    Procedural,
    Reference
}

public enum MemoryStatus
{
    Candidate,
    Approved,
    Superseded,
    Stale,
    Deleted
}

public enum SensitivityLevel
{
    Public,
    Internal,
    Sensitive,
    Restricted
}

public sealed record MemoryRecord
{
    public required string Id { get; init; }
    public required string ScopeType { get; init; }
    public string? ScopeId { get; init; }
    public MemoryCategory Category { get; init; }
    public required string Content { get; init; }
    public required string SourceType { get; init; }
    public string? SourceId { get; init; }
    public double Confidence { get; init; } = 1.0;
    public SensitivityLevel Sensitivity { get; init; } = SensitivityLevel.Internal;
    public MemoryStatus Status { get; init; } = MemoryStatus.Candidate;
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public required DateTimeOffset UpdatedAtUtc { get; init; }
    public DateTimeOffset? LastConfirmedAtUtc { get; init; }
}

public sealed record DecisionRecord
{
    public required string Id { get; init; }
    public required string WorkspaceId { get; init; }
    public required string Title { get; init; }
    public required string Decision { get; init; }
    public required string Rationale { get; init; }
    public string Status { get; init; } = "Active";
    public string? SourceSessionId { get; init; }
    public string? SupersedesId { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
}

public sealed record ActivityEvent
{
    public required string Id { get; init; }
    public string? SessionId { get; init; }
    public string? TaskId { get; init; }
    public string? ActionId { get; init; }
    public required DateTimeOffset TimestampUtc { get; init; }
    public required string EventType { get; init; }
    public string Severity { get; init; } = "Info";
    public required string RedactedPayloadJson { get; init; }
}
