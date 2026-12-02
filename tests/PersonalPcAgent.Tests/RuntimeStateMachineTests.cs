using PersonalPcAgent.Core.States;

namespace PersonalPcAgent.Tests;

public sealed class RuntimeStateMachineTests
{
    [Fact]
    public void StartsInStarting_AndAllowsValidLifecycleTransitions()
    {
        var sm = new RuntimeStateMachine();
        Assert.Equal(AgentRuntimeState.Starting, sm.CurrentState);

        var transitioned = new List<AgentRuntimeState>();
        sm.StateChanged += (_, t) => transitioned.Add(t.CurrentState);

        sm.TransitionTo(AgentRuntimeState.Idle, "Initialized");
        sm.TransitionTo(AgentRuntimeState.Interpreting, "User input");
        sm.TransitionTo(AgentRuntimeState.Executing, "Run tool");
        sm.TransitionTo(AgentRuntimeState.Verifying, "Check result");
        sm.TransitionTo(AgentRuntimeState.Idle, "Done");

        Assert.Equal(
            [AgentRuntimeState.Idle, AgentRuntimeState.Interpreting, AgentRuntimeState.Executing, AgentRuntimeState.Verifying, AgentRuntimeState.Idle],
            transitioned);
    }

    [Fact]
    public void RejectsInvalidTransition_FromStartingToExecuting()
    {
        var sm = new RuntimeStateMachine();
        Assert.False(sm.CanTransition(AgentRuntimeState.Executing));
        Assert.False(sm.TryTransition(AgentRuntimeState.Executing, "Bypass", out var transition));
        Assert.Null(transition);
        Assert.Equal(AgentRuntimeState.Starting, sm.CurrentState);
        Assert.Throws<InvalidOperationException>(() => sm.TransitionTo(AgentRuntimeState.Executing, "Bypass"));
    }
}
