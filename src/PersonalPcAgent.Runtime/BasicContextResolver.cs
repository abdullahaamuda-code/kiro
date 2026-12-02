using System.Text.RegularExpressions;
using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Memory;

namespace PersonalPcAgent.Runtime;

/// <summary>
/// Resolves workspace/task context using explicit precedence rather than recency alone (docs/02).
/// Precedence: explicit target > explicit task > session pin > session continuity > foreground window > FTS match.
/// </summary>
public sealed class BasicContextResolver : IContextResolver
{
    private readonly AgentStore _store;

    public BasicContextResolver(AgentStore store)
    {
        _store = store;
    }

    public async Task<ContextResolutionResult> ResolveAsync(
        string userInput,
        InteractionSession session,
        ForegroundContextSnapshot? foreground,
        CancellationToken cancellationToken)
    {
        var workspaces = await _store.ListWorkspacesAsync(cancellationToken);
        if (workspaces.Count == 0)
        {
            return new ContextResolutionResult
            {
                Confidence = 0.0,
                SwitchReason = "No workspaces registered yet.",
                ContextSources = ["none"]
            };
        }

        // 1. Explicit workspace mention in user input (highest priority, word-boundary safe).
        var explicitMatches = workspaces
            .Where(w => !string.IsNullOrWhiteSpace(w.Name) &&
                        Regex.IsMatch(userInput, $@"(?<!\w){Regex.Escape(w.Name)}(?!\w)", RegexOptions.IgnoreCase))
            .ToList();

        if (explicitMatches.Count == 1)
        {
            return new ContextResolutionResult
            {
                PrimaryWorkspaceId = explicitMatches[0].Id,
                Confidence = 0.98,
                ContextSources = ["explicit_target"],
                SwitchReason = $"Matched explicit workspace mention '{explicitMatches[0].Name}'."
            };
        }

        if (explicitMatches.Count > 1)
        {
            return new ContextResolutionResult
            {
                PrimaryWorkspaceId = null,
                RelatedWorkspaceIds = explicitMatches.Select(w => w.Id).ToList(),
                Confidence = 0.45,
                RequiresClarification = true,
                AmbiguityReason = $"Multiple workspaces matched: {string.Join(", ", explicitMatches.Select(w => w.Name))}.",
                ContextSources = ["explicit_target_ambiguous"]
            };
        }

        // 2. Explicit active task reference.
        var tasks = await _store.ListTasksAsync(cancellationToken);
        var activeTask = tasks.FirstOrDefault(t =>
            t.Status is AgentTaskStatus.Running or AgentTaskStatus.Paused or AgentTaskStatus.AwaitingApproval
            && userInput.Contains(t.Title, StringComparison.OrdinalIgnoreCase));
        if (activeTask is not null)
        {
            return new ContextResolutionResult
            {
                PrimaryWorkspaceId = activeTask.PrimaryWorkspaceId,
                ActiveTaskIds = [activeTask.Id],
                Confidence = 0.95,
                ContextSources = ["explicit_task"],
                SwitchReason = $"Matched explicit active task '{activeTask.Title}'."
            };
        }

        // 3. User-pinned workspace for this session.
        if (!string.IsNullOrWhiteSpace(session.PinnedWorkspaceId))
        {
            return new ContextResolutionResult
            {
                PrimaryWorkspaceId = session.PinnedWorkspaceId,
                Confidence = 0.95,
                ContextSources = ["session_pin"],
                SwitchReason = "Session workspace is pinned by user."
            };
        }

        // 4. Current-session continuity.
        if (!string.IsNullOrWhiteSpace(session.PrimaryWorkspaceId))
        {
            return new ContextResolutionResult
            {
                PrimaryWorkspaceId = session.PrimaryWorkspaceId,
                Confidence = 0.80,
                ContextSources = ["session_continuity"],
                SwitchReason = "Continuing primary workspace from current interaction session."
            };
        }

        // 5. Verified foreground window/title match against registered workspaces.
        if (foreground is not null && !string.IsNullOrWhiteSpace(foreground.WindowTitle))
        {
            var fgMatch = workspaces.FirstOrDefault(w =>
                foreground.WindowTitle.Contains(w.Name, StringComparison.OrdinalIgnoreCase));
            if (fgMatch is not null)
            {
                return new ContextResolutionResult
                {
                    PrimaryWorkspaceId = fgMatch.Id,
                    Confidence = 0.75,
                    ContextSources = ["foreground_window"],
                    SwitchReason = $"Matched active foreground window title '{foreground.WindowTitle}'."
                };
            }
        }

        // 6. Semantic / FTS5 memory match across workspaces.
        var ftsQuery = ContextAssembler.BuildSafeFtsQuery(userInput);
        if (!string.IsNullOrEmpty(ftsQuery))
        {
            try
            {
                var memHits = await _store.SearchMemoriesAsync(ftsQuery, scopeId: null, limit: 5, cancellationToken);
                var grouped = memHits
                    .Where(m => !string.IsNullOrWhiteSpace(m.ScopeId))
                    .GroupBy(m => m.ScopeId!)
                    .OrderByDescending(g => g.Count())
                    .ToList();

                if (grouped.Count == 1)
                {
                    return new ContextResolutionResult
                    {
                        PrimaryWorkspaceId = grouped[0].Key,
                        Confidence = 0.65,
                        RetrievedRecordIds = grouped[0].Select(m => m.Id).ToList(),
                        ContextSources = ["fts_memory_match"],
                        SwitchReason = "Resolved workspace via FTS5 memory match."
                    };
                }
            }
            catch
            {
                // Ignore malformed FTS tokens gracefully.
            }
        }

        return new ContextResolutionResult
        {
            PrimaryWorkspaceId = null,
            Confidence = 0.25,
            ContextSources = ["unassigned"],
            SwitchReason = "No explicit target or foreground match found; keeping workspace unassigned."
        };
    }
}
