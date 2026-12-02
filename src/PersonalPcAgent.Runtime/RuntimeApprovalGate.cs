using System.Collections.Concurrent;
using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Core.Models;

namespace PersonalPcAgent.Runtime;

/// <summary>
/// Thread-safe async approval gate used by <see cref="Execution.ExecutionBroker"/> to pause execution
/// until the user approves/denies via <see cref="AgentRuntime.ResolveApprovalAsync"/>, cancels, or times out.
/// Supports narrow session-scoped grants strictly for ReversibleLocalMutation tools.
/// </summary>
public sealed class RuntimeApprovalGate : IApprovalGate
{
    private sealed record PendingApproval(
        ApprovalRequest Request,
        TaskCompletionSource<ApprovalDecision> Tcs);

    private readonly ConcurrentDictionary<string, PendingApproval> _pending = new(StringComparer.Ordinal);
    private readonly HashSet<(string SessionId, string ToolName, string ScopeKey)> _sessionGrants = [];
    private readonly object _grantSync = new();

    private readonly Action<ApprovalRequest>? _onRequested;
    private readonly Action<ApprovalRequest, ApprovalDecision?>? _onResolved;

    public RuntimeApprovalGate(
        Action<ApprovalRequest>? onRequested = null,
        Action<ApprovalRequest, ApprovalDecision?>? onResolved = null)
    {
        _onRequested = onRequested;
        _onResolved = onResolved;
    }

    public int PendingCount => _pending.Count;

    public async Task<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.CanApproveForSession && HasSessionGrant(request))
        {
            return new ApprovalDecision(request.ApprovalId, Approved: true, AllowForSession: true);
        }

        var tcs = new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = new PendingApproval(request, tcs);
        _pending[request.ApprovalId] = entry;

        using var reg = cancellationToken.Register(() =>
        {
            if (_pending.TryRemove(request.ApprovalId, out var removed))
            {
                removed.Tcs.TrySetCanceled(cancellationToken);
            }
        });

        _onRequested?.Invoke(request);

        ApprovalDecision? decision = null;
        try
        {
            decision = await tcs.Task;
            return decision;
        }
        finally
        {
            _pending.TryRemove(request.ApprovalId, out _);
            _onResolved?.Invoke(request, decision);
        }
    }

    public bool Resolve(string approvalId, bool approved, bool allowForSession = false, string? grantedScopeProfile = null)
    {
        if (string.IsNullOrWhiteSpace(approvalId))
        {
            return false;
        }

        if (!_pending.TryRemove(approvalId, out var entry))
        {
            return false;
        }

        var effectiveAllowForSession = approved && allowForSession && entry.Request.CanApproveForSession;
        if (effectiveAllowForSession && !string.IsNullOrWhiteSpace(entry.Request.SessionId))
        {
            var scopeKey = NormalizeScopeKey(entry.Request);
            lock (_grantSync)
            {
                _sessionGrants.Add((entry.Request.SessionId!, entry.Request.ToolName, scopeKey));
            }
        }

        return entry.Tcs.TrySetResult(new ApprovalDecision(approvalId, approved, effectiveAllowForSession, grantedScopeProfile));
    }

    public void CancelAllPending()
    {
        foreach (var key in _pending.Keys.ToList())
        {
            if (_pending.TryRemove(key, out var entry))
            {
                entry.Tcs.TrySetCanceled();
            }
        }
    }

    public void ClearSessionGrants(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        lock (_grantSync)
        {
            _sessionGrants.RemoveWhere(g => g.SessionId.Equals(sessionId, StringComparison.Ordinal));
        }
    }

    public void ClearAllSessionGrants()
    {
        lock (_grantSync)
        {
            _sessionGrants.Clear();
        }
    }

    private bool HasSessionGrant(ApprovalRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.SessionId))
        {
            return false;
        }

        var scopeKey = NormalizeScopeKey(request);
        lock (_grantSync)
        {
            return _sessionGrants.Contains((request.SessionId, request.ToolName, scopeKey));
        }
    }

    private static string NormalizeScopeKey(ApprovalRequest request)
    {
        // Scope filesystem grants to directory/workspace rather than global wildcard.
        if (request.ToolName.StartsWith("fs.", StringComparison.OrdinalIgnoreCase) &&
            Path.IsPathRooted(request.TargetScope))
        {
            return Path.GetDirectoryName(request.TargetScope) ?? request.TargetScope;
        }

        return request.TargetScope;
    }
}
