using System.Text.Json;
using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Core.Tools;
using PersonalPcAgent.Memory;

namespace PersonalPcAgent.Runtime;

/// <summary>
/// Searches across ALL past session transcripts (FTS5) and durable memories without bloating prompts.
/// </summary>
public sealed class MemorySearchHistoryToolHandler : IToolHandler
{
    private readonly AgentStore _store;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "memory.search_history",
        Version = "1.0.0",
        Purpose = "Search past conversation transcripts across ALL sessions and durable memories by keyword or topic.",
        InputParameters =
        [
            new ToolParameterSpec("query", "string", true, "Keywords, names, or topic to search across all past chats and durable memories."),
            new ToolParameterSpec("limit", "integer", false, "Maximum number of transcript matches to return (1-15, default 8).")
        ],
        OutputSchemaDescription = "JSON object with matching durableMemories and sessionHits (each with sessionId, timestampUtc, role, contentSnippet).",
        PermissionClass = ToolPermissionClass.LowRiskLocalAction,
        SideEffectClass = ToolSideEffectClass.LocalReadOnly,
        Timeout = TimeSpan.FromSeconds(10),
        SupportsCancellation = true,
        IsIdempotent = true,
        VerificationMethod = "Assert query completed against SQLite history index.",
        Maturity = ToolMaturity.Supported
    };

    public MemorySearchHistoryToolHandler(AgentStore store) => _store = store;

    public async Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        var query = (request.Arguments.TryGetValue("query", out var qEl) ? qEl.GetString() : null) ?? string.Empty;
        var limit = 8;
        if (request.Arguments.TryGetValue("limit", out var limitEl) && limitEl.TryGetInt32(out var parsed))
        {
            limit = Math.Clamp(parsed, 1, 15);
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return new ToolExecutionResult
            {
                OperationId = request.OperationId,
                ToolName = Definition.Name,
                Succeeded = true,
                OutputJson = JsonSerializer.Serialize(new
                {
                    query,
                    sessionHits = Array.Empty<object>(),
                    durableMemories = Array.Empty<object>()
                }),
                Verification = new VerificationOutcome(true, "Empty search query returned 0 matches.")
            };
        }

        var sessionHits = await _store.SearchConversationHistoryAsync(
            query,
            limit: limit,
            excludeSessionId: request.SessionId,
            cancellationToken: cancellationToken);

        IReadOnlyList<MemoryRecord> memories = [];
        var fts = AgentStore.BuildSafeFtsQuery(query, minTokenLength: 3);
        if (!string.IsNullOrEmpty(fts))
        {
            try
            {
                memories = await _store.SearchMemoriesAsync(fts, scopeId: null, limit: 8, cancellationToken);
            }
            catch
            {
                memories = [];
            }
        }

        return new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = true,
            OutputJson = JsonSerializer.Serialize(new
            {
                query,
                sessionHits = sessionHits.Select(h => new
                {
                    sessionId = h.SessionId,
                    shortSessionId = h.SessionId.Length > 8 ? h.SessionId[..8] : h.SessionId,
                    timestampUtc = h.TimestampUtc,
                    role = h.Role,
                    snippet = h.ContentSnippet
                }),
                durableMemories = memories.Select(m => new
                {
                    m.Id,
                    category = m.Category.ToString(),
                    m.Content,
                    sourceSessionId = m.SourceId,
                    m.UpdatedAtUtc
                })
            }),
            Verification = new VerificationOutcome(true, $"Found {sessionHits.Count} chat match(es) and {memories.Count} durable memory match(es).")
        };
    }
}

/// <summary>
/// Loads the full chronological transcript + linked memories/decisions of any prior session (supports full ID or partial prefix).
/// </summary>
public sealed class MemoryGetSessionToolHandler : IToolHandler
{
    private const int MaxTurnContentChars = 1500;
    private readonly AgentStore _store;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "memory.get_session",
        Version = "1.0.0",
        Purpose = "Load the full turn-by-turn messages and linked memories of a previous chat session using its sessionId or short 8-char prefix.",
        InputParameters =
        [
            new ToolParameterSpec("sessionId", "string", true, "Full sessionId or 8-character prefix from <session_index> or memory.search_history."),
            new ToolParameterSpec("maxMessages", "integer", false, "Maximum messages to load (1-100, default 40).")
        ],
        OutputSchemaDescription = "JSON object with resolvedSessionId, chronological turns, linkedMemories, and linkedDecisions.",
        PermissionClass = ToolPermissionClass.LowRiskLocalAction,
        SideEffectClass = ToolSideEffectClass.LocalReadOnly,
        Timeout = TimeSpan.FromSeconds(10),
        SupportsCancellation = true,
        IsIdempotent = true,
        VerificationMethod = "Assert session transcript retrieved cleanly.",
        Maturity = ToolMaturity.Supported
    };

    public MemoryGetSessionToolHandler(AgentStore store) => _store = store;

    public async Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        var sessionId = (request.Arguments.TryGetValue("sessionId", out var sEl) ? sEl.GetString() : null) ?? string.Empty;
        var maxMessages = 40;
        if (request.Arguments.TryGetValue("maxMessages", out var maxEl) && maxEl.TryGetInt32(out var parsed))
        {
            maxMessages = Math.Clamp(parsed, 1, 100);
        }

        var resolvedId = await _store.ResolveSessionIdAsync(sessionId, cancellationToken) ?? sessionId.Trim().TrimStart('#');
        var turns = await _store.GetSessionTranscriptAsync(resolvedId, maxMessages, cancellationToken);
        var linkedMemories = await _store.ListMemoriesBySessionAsync(resolvedId, cancellationToken);
        var linkedDecisions = await _store.ListDecisionsBySessionAsync(resolvedId, cancellationToken);

        return new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = true,
            OutputJson = JsonSerializer.Serialize(new
            {
                requestedSessionId = sessionId,
                resolvedSessionId = resolvedId,
                messageCount = turns.Count,
                turns = turns.Select(t => new
                {
                    t.SessionId,
                    t.TimestampUtc,
                    t.Role,
                    content = TruncateForPrompt(t.ContentSnippet, MaxTurnContentChars)
                }),
                linkedMemories = linkedMemories.Select(m => new
                {
                    m.Id,
                    category = m.Category.ToString(),
                    m.Content,
                    m.UpdatedAtUtc
                }),
                linkedDecisions = linkedDecisions.Select(d => new
                {
                    d.Id,
                    d.Title,
                    d.Decision,
                    d.CreatedAtUtc
                })
            }),
            Verification = new VerificationOutcome(true, $"Loaded {turns.Count} message(s) and {linkedMemories.Count} linked memory(ies) from session '{resolvedId}'.")
        };
    }

    private static string TruncateForPrompt(string content, int maxChars)
    {
        if (string.IsNullOrEmpty(content) || content.Length <= maxChars)
        {
            return content;
        }

        return content[..maxChars].TrimEnd() + "... [truncated]";
    }
}

/// <summary>
/// Persists an important user preference, fact, or project detail into Durable Memories (memories + memories_fts),
/// deduplicating identical active statements in the same scope and linking to the originating session.
/// </summary>
public sealed class MemoryRememberToolHandler : IToolHandler
{
    private readonly AgentStore _store;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "memory.remember",
        Version = "1.0.0",
        Purpose = "Save an important preference, user detail, or long-term fact to Durable Memories so it is always recalled across sessions.",
        InputParameters =
        [
            new ToolParameterSpec("content", "string", true, "Concise factual statement or preference to remember."),
            new ToolParameterSpec("category", "string", false, "One of: Profile, Workspace, Episodic, Procedural, Reference (default Profile).")
        ],
        OutputSchemaDescription = "JSON object with saved memoryId, category, scopeType, and status.",
        PermissionClass = ToolPermissionClass.LowRiskLocalAction,
        SideEffectClass = ToolSideEffectClass.LocalReadOnly,
        Timeout = TimeSpan.FromSeconds(10),
        SupportsCancellation = true,
        IsIdempotent = false,
        VerificationMethod = "Assert durable memory persisted cleanly.",
        Maturity = ToolMaturity.Supported
    };

    public MemoryRememberToolHandler(AgentStore store) => _store = store;

    public async Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        var content = ((request.Arguments.TryGetValue("content", out var cEl) ? cEl.GetString() : null) ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(content))
        {
            return new ToolExecutionResult
            {
                OperationId = request.OperationId,
                ToolName = Definition.Name,
                Succeeded = false,
                ErrorCode = "EMPTY_MEMORY",
                ErrorMessage = "Memory content cannot be empty.",
                Verification = new VerificationOutcome(false, "Memory content cannot be empty.")
            };
        }

        var category = MemoryCategory.Profile;
        if (request.Arguments.TryGetValue("category", out var catEl) &&
            Enum.TryParse<MemoryCategory>(catEl.GetString(), ignoreCase: true, out var parsedCat))
        {
            category = parsedCat;
        }

        var scopeType = string.IsNullOrWhiteSpace(request.WorkspaceId) ? "Global" : "Workspace";
        var now = DateTimeOffset.UtcNow;

        var existing = await _store.FindActiveMemoryByContentAsync(content, request.WorkspaceId, cancellationToken);
        if (existing is not null)
        {
            var refreshed = existing with
            {
                SourceId = string.IsNullOrWhiteSpace(existing.SourceId) ? request.SessionId : existing.SourceId,
                UpdatedAtUtc = now,
                LastConfirmedAtUtc = now
            };
            await _store.SaveMemoryAsync(refreshed, cancellationToken);
            return new ToolExecutionResult
            {
                OperationId = request.OperationId,
                ToolName = Definition.Name,
                Succeeded = true,
                OutputJson = JsonSerializer.Serialize(new
                {
                    memoryId = refreshed.Id,
                    category = refreshed.Category.ToString(),
                    scopeType = refreshed.ScopeType,
                    status = "Refreshed",
                    sourceSessionId = refreshed.SourceId,
                    refreshed.Content
                }),
                Verification = new VerificationOutcome(true, $"Refreshed existing durable memory ({refreshed.Category}).")
            };
        }

        var record = new MemoryRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            ScopeType = scopeType,
            ScopeId = request.WorkspaceId,
            Category = category,
            Content = content,
            SourceType = "AgentRemember",
            SourceId = request.SessionId,
            Confidence = 1.0,
            Sensitivity = SensitivityLevel.Internal,
            Status = MemoryStatus.Approved,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            LastConfirmedAtUtc = now
        };

        await _store.SaveMemoryAsync(record, cancellationToken);
        return new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = true,
            OutputJson = JsonSerializer.Serialize(new
            {
                memoryId = record.Id,
                category = record.Category.ToString(),
                scopeType = record.ScopeType,
                status = record.Status.ToString(),
                sourceSessionId = record.SourceId,
                record.Content
            }),
            Verification = new VerificationOutcome(true, $"Saved durable memory ({record.Category}).")
        };
    }
}
