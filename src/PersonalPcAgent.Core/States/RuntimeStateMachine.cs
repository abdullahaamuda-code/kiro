namespace PersonalPcAgent.Core.States;

/// <summary>
/// Formal runtime states reflected by the UI presence and panels (docs/07).
/// </summary>
public enum AgentRuntimeState
{
    Starting,
    Idle,
    Listening,
    Transcribing,
    Interpreting,
    Planning,
    AwaitingApproval,
    Executing,
    Verifying,
    Speaking,
    Paused,
    Cancelled,
    Offline,
    Error
}

public sealed record RuntimeStateTransition(
    AgentRuntimeState PreviousState,
    AgentRuntimeState CurrentState,
    string Reason,
    DateTimeOffset TimestampUtc);

/// <summary>
/// Thread-safe formal state machine enforcing valid runtime state transitions.
/// </summary>
public sealed class RuntimeStateMachine
{
    private static readonly IReadOnlyDictionary<AgentRuntimeState, HashSet<AgentRuntimeState>> AllowedTransitions =
        new Dictionary<AgentRuntimeState, HashSet<AgentRuntimeState>>
        {
            [AgentRuntimeState.Starting] = [AgentRuntimeState.Idle, AgentRuntimeState.Offline, AgentRuntimeState.Error],
            [AgentRuntimeState.Idle] = [
                AgentRuntimeState.Listening, AgentRuntimeState.Interpreting, AgentRuntimeState.Planning,
                AgentRuntimeState.Executing, AgentRuntimeState.Speaking, AgentRuntimeState.Offline, AgentRuntimeState.Error
            ],
            [AgentRuntimeState.Listening] = [
                AgentRuntimeState.Transcribing, AgentRuntimeState.Interpreting, AgentRuntimeState.Idle,
                AgentRuntimeState.Cancelled, AgentRuntimeState.Offline, AgentRuntimeState.Error
            ],
            [AgentRuntimeState.Transcribing] = [
                AgentRuntimeState.Interpreting, AgentRuntimeState.Idle, AgentRuntimeState.Cancelled,
                AgentRuntimeState.Offline, AgentRuntimeState.Error
            ],
            [AgentRuntimeState.Interpreting] = [
                AgentRuntimeState.Planning, AgentRuntimeState.AwaitingApproval, AgentRuntimeState.Executing,
                AgentRuntimeState.Speaking, AgentRuntimeState.Idle, AgentRuntimeState.Cancelled,
                AgentRuntimeState.Offline, AgentRuntimeState.Error
            ],
            [AgentRuntimeState.Planning] = [
                AgentRuntimeState.AwaitingApproval, AgentRuntimeState.Executing, AgentRuntimeState.Speaking,
                AgentRuntimeState.Idle, AgentRuntimeState.Paused, AgentRuntimeState.Cancelled,
                AgentRuntimeState.Offline, AgentRuntimeState.Error
            ],
            [AgentRuntimeState.AwaitingApproval] = [
                AgentRuntimeState.Executing, AgentRuntimeState.Planning, AgentRuntimeState.Paused,
                AgentRuntimeState.Cancelled, AgentRuntimeState.Idle, AgentRuntimeState.Error
            ],
            [AgentRuntimeState.Executing] = [
                AgentRuntimeState.Verifying, AgentRuntimeState.AwaitingApproval, AgentRuntimeState.Paused,
                AgentRuntimeState.Cancelled, AgentRuntimeState.Offline, AgentRuntimeState.Error
            ],
            [AgentRuntimeState.Verifying] = [
                AgentRuntimeState.Planning, AgentRuntimeState.Speaking, AgentRuntimeState.Idle,
                AgentRuntimeState.Executing, AgentRuntimeState.Cancelled, AgentRuntimeState.Error
            ],
            [AgentRuntimeState.Speaking] = [
                AgentRuntimeState.Idle, AgentRuntimeState.Listening, AgentRuntimeState.Cancelled, AgentRuntimeState.Error
            ],
            [AgentRuntimeState.Paused] = [
                AgentRuntimeState.Planning, AgentRuntimeState.Executing, AgentRuntimeState.AwaitingApproval,
                AgentRuntimeState.Cancelled, AgentRuntimeState.Idle, AgentRuntimeState.Error
            ],
            [AgentRuntimeState.Cancelled] = [AgentRuntimeState.Idle, AgentRuntimeState.Error],
            [AgentRuntimeState.Offline] = [AgentRuntimeState.Idle, AgentRuntimeState.Starting, AgentRuntimeState.Error],
            [AgentRuntimeState.Error] = [AgentRuntimeState.Idle, AgentRuntimeState.Starting, AgentRuntimeState.Offline]
        };

    private readonly object _sync = new();
    private AgentRuntimeState _current = AgentRuntimeState.Starting;

    public event EventHandler<RuntimeStateTransition>? StateChanged;

    public AgentRuntimeState CurrentState
    {
        get { lock (_sync) return _current; }
    }

    public bool CanTransition(AgentRuntimeState nextState)
    {
        lock (_sync)
        {
            return _current == nextState ||
                   (AllowedTransitions.TryGetValue(_current, out var allowed) && allowed.Contains(nextState));
        }
    }

    public bool TryTransition(AgentRuntimeState nextState, string reason, out RuntimeStateTransition? transition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        lock (_sync)
        {
            if (_current == nextState)
            {
                transition = null;
                return true;
            }

            if (!AllowedTransitions.TryGetValue(_current, out var allowed) || !allowed.Contains(nextState))
            {
                transition = null;
                return false;
            }

            var prev = _current;
            _current = nextState;
            transition = new RuntimeStateTransition(prev, nextState, reason, DateTimeOffset.UtcNow);
        }

        StateChanged?.Invoke(this, transition);
        return true;
    }

    public RuntimeStateTransition TransitionTo(AgentRuntimeState nextState, string reason)
    {
        if (!TryTransition(nextState, reason, out var transition))
        {
            throw new InvalidOperationException($"Invalid runtime state transition from '{CurrentState}' to '{nextState}'.");
        }

        return transition ?? new RuntimeStateTransition(nextState, nextState, reason, DateTimeOffset.UtcNow);
    }
}
