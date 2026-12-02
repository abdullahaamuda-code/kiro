namespace PersonalPcAgent.Core.Models;

public enum WorkspaceKind
{
    Project,
    Topic,
    General
}

public sealed record Workspace
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public WorkspaceKind Kind { get; init; } = WorkspaceKind.Project;
    public string Description { get; init; } = string.Empty;
    public string Status { get; init; } = "Active";
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public required DateTimeOffset UpdatedAtUtc { get; init; }
}

public sealed record WorkspaceRoot
{
    public required string Id { get; init; }
    public required string WorkspaceId { get; init; }
    public required string CanonicalPath { get; init; }
    public string PermissionProfile { get; init; } = "ReadOnly";
    public IReadOnlyList<string> IncludeRules { get; init; } = ["**/*"];
    public IReadOnlyList<string> ExcludeRules { get; init; } = [
        ".git/**", "bin/**", "obj/**", "node_modules/**", ".env", ".env.*", "*.pem", "*.key", "*.pfx"
    ];
    public required DateTimeOffset RegisteredAtUtc { get; init; }
}

public sealed record ForegroundContextSnapshot
{
    public nint WindowHandle { get; init; }
    public int ProcessId { get; init; }
    public string ProcessName { get; init; } = string.Empty;
    public string WindowTitle { get; init; } = string.Empty;
    public DateTimeOffset CapturedAtUtc { get; init; }
}

public sealed record ContextResolutionResult
{
    public string? PrimaryWorkspaceId { get; init; }
    public IReadOnlyList<string> RelatedWorkspaceIds { get; init; } = [];
    public IReadOnlyList<string> ActiveTaskIds { get; init; } = [];
    public IReadOnlyList<string> ContextSources { get; init; } = [];
    public double Confidence { get; init; }
    public string? AmbiguityReason { get; init; }
    public IReadOnlyList<string> RetrievedRecordIds { get; init; } = [];
    public string SwitchReason { get; init; } = string.Empty;
    public bool RequiresClarification { get; init; }
}
