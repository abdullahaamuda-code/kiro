using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Memory;

namespace PersonalPcAgent.Runtime;

/// <summary>
/// Assembles a compact, bounded context packet for a fresh interaction session (docs/02).
/// </summary>
public sealed class ContextAssembler : IContextAssembler
{
    private readonly AgentStore _store;
    private readonly IContextResolver _resolver;

    public ContextAssembler(AgentStore store, IContextResolver resolver)
    {
        _store = store;
        _resolver = resolver;
    }

    public async Task<ContextPacket> AssembleAsync(
        string userInput,
        InteractionSession session,
        ForegroundContextSnapshot? foreground,
        CancellationToken cancellationToken)
    {
        var resolution = await _resolver.ResolveAsync(userInput, session, foreground, cancellationToken);
        var workspaces = await _store.ListWorkspacesAsync(cancellationToken);
        var primaryWorkspace = resolution.PrimaryWorkspaceId is null
            ? null
            : workspaces.FirstOrDefault(w => w.Id == resolution.PrimaryWorkspaceId);

        IReadOnlyList<MemoryRecord> memories = [];
        if (!string.IsNullOrWhiteSpace(userInput))
        {
            var ftsQuery = BuildSafeFtsQuery(userInput);
            if (!string.IsNullOrEmpty(ftsQuery))
            {
                try
                {
                    memories = await _store.SearchMemoriesAsync(ftsQuery, resolution.PrimaryWorkspaceId, limit: 10, cancellationToken);
                }
                catch
                {
                    memories = [];
                }
            }
        }

        if (memories.Count == 0 && resolution.PrimaryWorkspaceId is not null)
        {
            memories = await _store.ListMemoriesAsync(resolution.PrimaryWorkspaceId, limit: 10, cancellationToken);
        }

        IReadOnlyList<DecisionRecord> decisions = resolution.PrimaryWorkspaceId is null
            ? []
            : await _store.ListDecisionsAsync(resolution.PrimaryWorkspaceId, limit: 8, cancellationToken);

        var summaries = await _store.ListRecentSummariesAsync(resolution.PrimaryWorkspaceId, limit: 5, cancellationToken);
        var sessionCatalog = await _store.ListSessionCatalogAsync(limit: 15, excludeSessionId: session.Id, cancellationToken);
        IReadOnlyList<ConversationSearchHit> historyHits = string.IsNullOrWhiteSpace(userInput)
            ? []
            : await _store.SearchConversationHistoryAsync(userInput, limit: 5, excludeSessionId: session.Id, cancellationToken);

        var tasks = (await _store.ListTasksAsync(cancellationToken))
            .Where(t => t.Status is AgentTaskStatus.Running or AgentTaskStatus.Paused or AgentTaskStatus.AwaitingApproval or AgentTaskStatus.RecoveryRequired)
            .Where(t => resolution.PrimaryWorkspaceId is null || t.PrimaryWorkspaceId == resolution.PrimaryWorkspaceId)
            .Take(5)
            .ToList();

        return new ContextPacket(
            resolution.PrimaryWorkspaceId,
            primaryWorkspace,
            memories,
            decisions,
            summaries,
            tasks,
            foreground,
            resolution,
            sessionCatalog,
            historyHits);
    }

    internal static string BuildSafeFtsQuery(string input) =>
        AgentStore.BuildSafeFtsQuery(input, minTokenLength: 3);
}
