using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Core.States;
using PersonalPcAgent.Memory;
using PersonalPcAgent.Runtime;

namespace PersonalPcAgent.Tests;

public sealed class AgentRuntimeAndContextTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "PersonalPcAgentRuntimeTests_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SummonCreatesFreshSession_DismissCheckpoints_AndNextSummonIsDistinct()
    {
        var runtime = new AgentRuntime(new AppDataPaths(_tempDir));
        await runtime.InitializeAsync();
        Assert.Equal(AgentRuntimeState.Idle, runtime.StateMachine.CurrentState);

        var session1 = await runtime.BeginFreshSessionAsync(InteractionMode.Ask);
        var reply1 = await runtime.SubmitTextInputAsync("system status");
        Assert.Contains("osDescription", reply1.ResponseText);
        Assert.Equal(AgentRuntimeState.Idle, runtime.StateMachine.CurrentState);

        await runtime.DismissSessionAsync();
        Assert.Null(runtime.ActiveSession);

        var persisted1 = await runtime.Store.GetSessionAsync(session1.Id);
        Assert.NotNull(persisted1);
        Assert.Equal(SessionStatus.Closed, persisted1.Status);
        Assert.NotNull(persisted1.SummaryId);

        var session2 = await runtime.BeginFreshSessionAsync(InteractionMode.Ask);
        Assert.NotEqual(session1.Id, session2.Id);
    }

    [Fact]
    public async Task ContextResolver_FollowsExplicitTargetPrecedence_AndDetectsAmbiguity()
    {
        var runtime = new AgentRuntime(new AppDataPaths(_tempDir));
        await runtime.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        await runtime.Store.SaveWorkspaceAsync(new Workspace
        {
            Id = "ws-auto",
            Name = "PC Automation",
            Kind = WorkspaceKind.Topic,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });
        await runtime.Store.SaveWorkspaceAsync(new Workspace
        {
            Id = "ws-sample",
            Name = "SampleApp",
            Kind = WorkspaceKind.Project,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });

        await runtime.BeginFreshSessionAsync(InteractionMode.Ask);
        var replyAuto = await runtime.SubmitTextInputAsync("Continue the PC Automation discussion");
        Assert.Equal("ws-auto", replyAuto.WorkspaceId);

        // Explicit mention of SampleApp switches immediately inside the session
        var replySample = await runtime.SubmitTextInputAsync("Switch to SampleApp now");
        Assert.Equal("ws-sample", replySample.WorkspaceId);

        // Mentioning both triggers ambiguity clarification
        var replyBoth = await runtime.SubmitTextInputAsync("Compare SampleApp with PC Automation");
        Assert.True(replyBoth.RequiresClarification);
    }
}
