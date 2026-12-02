using PersonalPcAgent.Core.Models;

namespace PersonalPcAgent.Core.Interfaces;

public sealed record SessionCatalogEntry(
    string SessionId,
    DateTimeOffset LastActivityUtc,
    int TurnCount,
    string Preview);

public sealed record ConversationSearchHit(
    string SessionId,
    DateTimeOffset TimestampUtc,
    string Role,
    string ContentSnippet);

public sealed record ContextPacket(
    string? PrimaryWorkspaceId,
    Workspace? PrimaryWorkspace,
    IReadOnlyList<MemoryRecord> RelevantMemories,
    IReadOnlyList<DecisionRecord> RelevantDecisions,
    IReadOnlyList<SessionSummary> RecentSummaries,
    IReadOnlyList<TaskRecord> ActiveTasks,
    ForegroundContextSnapshot? ForegroundSnapshot,
    ContextResolutionResult Resolution,
    IReadOnlyList<SessionCatalogEntry>? SessionCatalog = null,
    IReadOnlyList<ConversationSearchHit>? RelevantHistoryHits = null);

public interface IContextAssembler
{
    Task<ContextPacket> AssembleAsync(
        string userInput,
        InteractionSession session,
        ForegroundContextSnapshot? foreground,
        CancellationToken cancellationToken);
}

public sealed record WebSearchResult(
    string Title,
    string Url,
    string Snippet,
    string SourceEngine,
    DateTimeOffset RetrievedAtUtc);

public sealed record SearchProviderCheckResult(
    string Provider,
    bool Passed,
    bool Skipped,
    string Message,
    int ResultCount,
    long ElapsedMs);

public sealed record SearchReport(
    IReadOnlyList<WebSearchResult> Results,
    string? UsedEngine,
    string? FriendlyNotice,
    IReadOnlyList<SearchProviderCheckResult> Attempts);

public interface IStructuredSearchProvider : ISearchProvider
{
    Task<IReadOnlyList<WebSearchResult>> SearchDetailedAsync(
        string query,
        int maxResults,
        CancellationToken cancellationToken);
}

public sealed record LlmProviderProfile
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string BaseUrl { get; init; }
    public required string ModelId { get; init; }
    public bool SupportsVision { get; init; }
    public bool SupportsToolCalls { get; init; } = true;
    public int MaxContextTokens { get; init; } = 128_000;
}

public sealed record ProviderConfig
{
    public string LlmBaseUrl { get; init; } = string.Empty;
    public string LlmModelId { get; init; } = string.Empty;
    public bool LlmSupportsVision { get; init; }
    public bool LlmSupportsToolCalls { get; init; } = true;
    public int LlmMaxContextTokens { get; init; } = 128_000;
    public string ExecutionPermissionMode { get; init; } = "AutoReadAskWrite";
    public string VisionBaseUrl { get; init; } = string.Empty;
    public string VisionModelId { get; init; } = string.Empty;
    public string? ActiveLlmProfileId { get; init; }
    public IReadOnlyList<LlmProviderProfile> LlmProfiles { get; init; } = [];

    public string SttProvider { get; init; } = "GroqWhisper";
    public string SttModelId { get; init; } = "whisper-large-v3-turbo";
    public string SttLanguage { get; init; } = "en";

    public string TtsProvider { get; init; } = "Cartesia";
    public string TtsModelId { get; init; } = "sonic-3.6";
    public string TtsVoiceId { get; init; } = string.Empty;
    public string CartesiaVersion { get; init; } = "2026-08-14";

    public string SearchEngine { get; init; } = "Auto";
    public string SearXngBaseUrl { get; init; } = string.Empty;
}
