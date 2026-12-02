using System.Text.Json;

namespace PersonalPcAgent.Core.Tools;

public enum ToolPermissionClass
{
    ReadOnlyApprovedScope,
    LowRiskLocalAction,
    ReversibleLocalMutation,
    DestructiveOrHardToReverse,
    ExternallyVisibleOrSensitive,
    PrivilegedSystemChanging
}

public enum ToolSideEffectClass
{
    None,
    LocalReadOnly,
    LocalMutation,
    ExternalOrDestructive
}

public enum ToolMaturity
{
    Experimental,
    Supported,
    Unavailable
}

public sealed record ToolParameterSpec(
    string Name,
    string Type,
    bool Required,
    string Description);

public sealed record ToolDefinition
{
    public required string Name { get; init; }
    public string Version { get; init; } = "1.0.0";
    public required string Purpose { get; init; }
    public IReadOnlyList<ToolParameterSpec> InputParameters { get; init; } = [];
    public string OutputSchemaDescription { get; init; } = "JSON object";
    public required ToolPermissionClass PermissionClass { get; init; }
    public required ToolSideEffectClass SideEffectClass { get; init; }
    public IReadOnlyList<string> Preconditions { get; init; } = [];
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(15);
    public bool SupportsCancellation { get; init; } = true;
    public bool IsIdempotent { get; init; }
    public required string VerificationMethod { get; init; }
    public ToolMaturity Maturity { get; init; } = ToolMaturity.Experimental;
}

public sealed record ToolInvocationRequest
{
    public required string OperationId { get; init; }
    public required string ToolName { get; init; }
    public required string SessionId { get; init; }
    public string? TaskId { get; init; }
    public string? WorkspaceId { get; init; }
    public required IReadOnlyDictionary<string, JsonElement> Arguments { get; init; }
    public bool ExplicitUserApprovalGranted { get; init; }
}

public sealed record PolicyDecision(
    bool IsAllowed,
    bool RequiresUserApproval,
    string Reason,
    string? DeniedErrorCode = null);

public sealed record VerificationOutcome(
    bool Verified,
    string Summary);

public sealed record ToolExecutionResult
{
    public required string OperationId { get; init; }
    public required string ToolName { get; init; }
    public required bool Succeeded { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public string? OutputJson { get; init; }
    public required VerificationOutcome Verification { get; init; }
    public DateTimeOffset CompletedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}
