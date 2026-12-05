using System.Text.Json;
using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Core.Tools;
using PersonalPcAgent.Memory;
using PersonalPcAgent.Memory.Migrations;
using PersonalPcAgent.Runtime;

namespace PersonalPcAgent.Tests;

public sealed class PolishAndMemoryAuditTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "PersonalPcAgentAuditTests_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void LiveFrameChangeDetector_DetectsMeaningfulChanges_AndIgnoresStaticOrMinorNoise()
    {
        const int w = 64;
        const int h = 64;
        var frameA = CreateSolidBgra(w, h, b: 40, g: 40, r: 40);
        var fpA = LiveFrameChangeDetector.ComputeLumaFingerprintFromBgra(frameA, w, h);

        Assert.Equal(LiveFrameChangeDetector.FingerprintLength, fpA.Length);
        Assert.True(LiveFrameChangeDetector.HasMeaningfulChange(null, fpA));
        Assert.False(LiveFrameChangeDetector.HasMeaningfulChange(fpA, fpA));

        // Minor 2-luma-level jitter stays below threshold
        var frameMinor = CreateSolidBgra(w, h, b: 42, g: 42, r: 42);
        var fpMinor = LiveFrameChangeDetector.ComputeLumaFingerprintFromBgra(frameMinor, w, h);
        Assert.False(LiveFrameChangeDetector.HasMeaningfulChange(fpA, fpMinor));

        // Meaningful UI/window switch crosses threshold
        var frameChanged = CreateSolidBgra(w, h, b: 190, g: 190, r: 190);
        var fpChanged = LiveFrameChangeDetector.ComputeLumaFingerprintFromBgra(frameChanged, w, h);
        Assert.True(LiveFrameChangeDetector.HasMeaningfulChange(fpA, fpChanged));
    }

    [Fact]
    public async Task BuildSafeFtsQuery_EscapesPunctuationAndOperators_AndFindsMultiWordHistory()
    {
        Assert.Equal(string.Empty, AgentStore.BuildSafeFtsQuery("??? +++ --- *** () \"\""));

        var fts = AgentStore.BuildSafeFtsQuery("C++ \"foo-bar\" AND status? (v2)");
        Assert.Contains("\"foo\"", fts);
        Assert.Contains("\"bar\"", fts);
        Assert.Contains("\"status\"", fts);
        Assert.Contains("\"v2\"", fts);
        Assert.DoesNotContain("?", fts);
        Assert.DoesNotContain("*", fts);

        var paths = new AppDataPaths(_tempDir);
        paths.EnsureDirectoriesExist();
        var factory = new SqliteConnectionFactory(paths.DatabasePath);
        await new MigrationRunner(factory).ApplyMigrationsAsync();
        var store = new AgentStore(factory);

        var now = DateTimeOffset.UtcNow;
        var sid = Guid.NewGuid().ToString("N");
        await store.CreateSessionAsync(new InteractionSession
        {
            Id = sid,
            StartedAtUtc = now,
            Status = SessionStatus.Active,
            Mode = InteractionMode.Ask
        });
        await store.AppendSessionEventAsync(new SessionEvent
        {
            Id = Guid.NewGuid().ToString("N"),
            SessionId = sid,
            TimestampUtc = now,
            EventType = "UserInput",
            Source = "LiveCall",
            RedactedPayloadJson = JsonSerializer.Serialize(new { text = "Debug the C++ linker error in AudioEngine.cpp?" })
        });

        var hits = await store.SearchConversationHistoryAsync("AudioEngine.cpp? linker!", limit: 5);
        Assert.Single(hits);
        Assert.Equal(sid, hits[0].SessionId);
        Assert.Contains("AudioEngine.cpp", hits[0].ContentSnippet);
    }

    [Fact]
    public async Task MemorySystem_PreservesGlobalMemories_LinksToSessions_AndAvoidsEmptySessionClutter()
    {
        var paths = new AppDataPaths(_tempDir);
        var runtime = new AgentRuntime(paths);
        await runtime.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        await runtime.Store.SaveWorkspaceAsync(new Workspace
        {
            Id = "ws-kiro",
            Name = "Kiro",
            Kind = WorkspaceKind.Project,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });

        // 1. Opening and dismissing a 0-turn session must not create empty summary clutter
        var emptySession = await runtime.BeginFreshSessionAsync(InteractionMode.Ask);
        await runtime.DismissSessionAsync();
        var emptyClosed = await runtime.Store.GetSessionAsync(emptySession.Id);
        Assert.NotNull(emptyClosed);
        Assert.Equal(SessionStatus.Closed, emptyClosed!.Status);
        Assert.Empty(await runtime.Store.ListRecentSummariesAsync(limit: 10));

        // 2. Active session with a turn + memory_remember creates linked memory and deduplicates repeats
        var activeSession = await runtime.BeginFreshSessionAsync(InteractionMode.Ask);
        await runtime.SubmitTextInputAsync("system status");

        var rememberHandler = new MemoryRememberToolHandler(runtime.Store);
        var rememberArgs = new Dictionary<string, JsonElement>
        {
            ["content"] = JsonSerializer.SerializeToElement("User prefers concise British English responses."),
            ["category"] = JsonSerializer.SerializeToElement("Profile")
        };

        var res1 = await rememberHandler.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "op-1",
            ToolName = "memory.remember",
            SessionId = activeSession.Id,
            WorkspaceId = null,
            Arguments = rememberArgs
        }, CancellationToken.None);
        Assert.True(res1.Succeeded);

        // Repeat with same content in same scope refreshes instead of duplicating
        var res2 = await rememberHandler.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "op-2",
            ToolName = "memory.remember",
            SessionId = activeSession.Id,
            WorkspaceId = null,
            Arguments = rememberArgs
        }, CancellationToken.None);
        Assert.True(res2.Succeeded);
        Assert.Contains("Refreshed", res2.OutputJson);

        // Global memory (ScopeId == null) must still be returned when querying inside a workspace
        var listedInWorkspace = await runtime.Store.ListMemoriesAsync("ws-kiro");
        Assert.Single(listedInWorkspace);
        var ftsHitsInWorkspace = await runtime.Store.SearchMemoriesAsync(
            AgentStore.BuildSafeFtsQuery("British English"),
            scopeId: "ws-kiro");
        Assert.Single(ftsHitsInWorkspace);

        // 3. memory.get_session supports #-prefixed partial 8-char IDs and returns linkedMemories
        var getSessionHandler = new MemoryGetSessionToolHandler(runtime.Store);
        var sessionRes = await getSessionHandler.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "op-3",
            ToolName = "memory.get_session",
            SessionId = activeSession.Id,
            Arguments = new Dictionary<string, JsonElement>
            {
                ["sessionId"] = JsonSerializer.SerializeToElement("#" + activeSession.Id[..8])
            }
        }, CancellationToken.None);

        Assert.True(sessionRes.Succeeded);
        Assert.NotNull(sessionRes.OutputJson);
        using var doc = JsonDocument.Parse(sessionRes.OutputJson!);
        Assert.Equal(activeSession.Id, doc.RootElement.GetProperty("resolvedSessionId").GetString());
        Assert.Equal(2, doc.RootElement.GetProperty("messageCount").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("linkedMemories").GetArrayLength());
    }

    [Fact]
    public void FullSpeechAndLinkExtraction_ReadsTablesInFull_AndNeverRecitesRawUrls()
    {
        var markdown = """
            ## iPhone vs Samsung

            | Phone | Battery | Camera |
            | :--- | :--- | :--- |
            | iPhone 16 Pro | 3582 mAh | 48MP Triple |
            | Galaxy S25 Ultra | 5000 mAh | 200MP Quad |

            Check [GSMArena](https://www.gsmarena.com/compare) or https://www.apple.com/iphone for specs.
            <spoken_summary>I compared iPhone vs Samsung — full details are in the chat.</spoken_summary>
            """;

        var links = AgentRuntime.ExtractLinksFromMarkdown(markdown);
        Assert.Equal(2, links.Count);
        Assert.Equal("GSMArena", links[0].Label);
        Assert.Equal("https://www.gsmarena.com/compare", links[0].Url);
        Assert.Equal("https://www.apple.com/iphone", links[1].Url);

        AgentRuntime.ExtractVisualAndSpokenText(markdown, out var visual, out var fullSpoken, speakFull: true);
        Assert.DoesNotContain("<spoken_summary>", visual);
        Assert.Contains("3582 mAh", fullSpoken);
        Assert.Contains("5000 mAh", fullSpoken);
        Assert.Contains("200MP Quad", fullSpoken);
        Assert.Contains("GSMArena", fullSpoken);
        Assert.DoesNotContain("https://", fullSpoken);
        Assert.Contains("popped up", fullSpoken, StringComparison.OrdinalIgnoreCase);
    }

    private static byte[] CreateSolidBgra(int width, int height, byte b, byte g, byte r)
    {
        var bytes = new byte[width * height * 4];
        for (var i = 0; i < bytes.Length; i += 4)
        {
            bytes[i] = b;
            bytes[i + 1] = g;
            bytes[i + 2] = r;
            bytes[i + 3] = 255;
        }
        return bytes;
    }
}
