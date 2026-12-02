using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Memory;
using PersonalPcAgent.Memory.Migrations;

namespace PersonalPcAgent.Tests;

public sealed class MemoryStoreAndBackupTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "PersonalPcAgentMemTests_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Migrations_EnableFts5_AndMemoryDeleteRemovesFromSearchIndex()
    {
        var paths = new AppDataPaths(_tempDir);
        paths.EnsureDirectoriesExist();

        var factory = new SqliteConnectionFactory(paths.DatabasePath);
        var runner = new MigrationRunner(factory);
        var applied = await runner.ApplyMigrationsAsync();
        Assert.Equal(2, applied);
        Assert.Equal(0, await runner.ApplyMigrationsAsync()); // Idempotent

        Assert.True(await factory.IsFts5AvailableAsync());

        var store = new AgentStore(factory);
        var now = DateTimeOffset.UtcNow;

        await store.SaveWorkspaceAsync(new Workspace
        {
            Id = "ws-sample",
            Name = "SampleApp",
            Kind = WorkspaceKind.Project,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });

        await store.SaveMemoryAsync(new MemoryRecord
        {
            Id = "mem-1",
            ScopeType = "workspace",
            ScopeId = "ws-sample",
            Category = MemoryCategory.Workspace,
            Content = "SampleApp uses OAuth PKCE authentication flow.",
            SourceType = "session",
            SourceId = "s-1",
            Status = MemoryStatus.Approved,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });

        var hits = await store.SearchMemoriesAsync("PKCE", "ws-sample");
        Assert.Single(hits);
        Assert.Equal("mem-1", hits[0].Id);

        await store.DeleteMemoryAsync("mem-1");
        var afterDelete = await store.SearchMemoriesAsync("PKCE", "ws-sample");
        Assert.Empty(afterDelete);
    }

    [Fact]
    public async Task TaskPersistsIndependently_AndVacuumIntoBackupVerifiesCleanly()
    {
        var paths = new AppDataPaths(_tempDir);
        paths.EnsureDirectoriesExist();

        var factory = new SqliteConnectionFactory(paths.DatabasePath);
        await new MigrationRunner(factory).ApplyMigrationsAsync();

        var store = new AgentStore(factory);
        var now = DateTimeOffset.UtcNow;

        await store.SaveTaskAsync(new TaskRecord
        {
            Id = "task-42",
            Title = "Inspect authentication flow",
            OriginalInstruction = "Inspect the authentication flow in SampleApp",
            Status = AgentTaskStatus.Running,
            BackgroundCapable = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });

        var tasks = await store.ListTasksAsync();
        Assert.Single(tasks);
        Assert.Equal(AgentTaskStatus.Running, tasks[0].Status);

        var backupSvc = new SqliteDatabaseBackupService(factory);
        var backupFile = await backupSvc.CreateBackupAsync(paths.BackupsDirectory);
        Assert.True(File.Exists(backupFile));
        Assert.True(await backupSvc.VerifyIntegrityAsync(backupFile));
    }
}
