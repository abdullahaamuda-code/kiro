using System.Net;
using System.Text;
using System.Text.Json;
using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Core.States;
using PersonalPcAgent.Memory;
using PersonalPcAgent.Providers;
using PersonalPcAgent.Runtime;
using PersonalPcAgent.Security;

namespace PersonalPcAgent.Tests;

public sealed class ProvidersAndContextTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "PersonalPcAgentProvTests_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ApiKeyPool_RotatesOn429And401_AndMasksKeys()
    {
        var store = new DpapiSecretStore(Path.Combine(_tempDir, "secrets"));
        var logger = new StructuredFileLogger(Path.Combine(_tempDir, "logs"));
        var pool = new ApiKeyPool("test_pool", store, logger);

        await pool.SaveKeysAsync(["key-first-1111", "key-second-2222", "key-third-3333"]);
        var masked = await pool.GetMaskedKeysAsync();
        Assert.Equal(["key-...1111", "key-...2222", "key-...3333"], masked);

        var seen = new List<string>();
        var result = await pool.ExecuteWithFailoverAsync((key, _) =>
        {
            seen.Add(key);
            if (key == "key-first-1111") throw new ProviderHttpException(HttpStatusCode.TooManyRequests, "429");
            if (key == "key-second-2222") throw new ProviderHttpException(HttpStatusCode.Unauthorized, "401");
            return Task.FromResult("ok-" + key);
        }, CancellationToken.None);

        Assert.Equal("ok-key-third-3333", result);
        Assert.Equal(3, seen.Count);
    }

    [Fact]
    public async Task OpenAiCompatibleModelProvider_PostsToConfiguredBaseUrlAndParsesReply()
    {
        string? capturedUrl = null;
        string? capturedBody = null;
        var handler = new StubHttpHandler(async req =>
        {
            capturedUrl = req.RequestUri?.ToString();
            capturedBody = await req.Content!.ReadAsStringAsync();
            return JsonOk(new { choices = new[] { new { message = new { content = "Hello from custom endpoint" } } } });
        });

        var cfg = new ProviderConfig { LlmBaseUrl = "http://localhost:11434", LlmModelId = "qwen2.5:7b" };
        var provider = new OpenAiCompatibleModelProvider(new HttpClient(handler), () => cfg);

        var reply = await provider.CompleteAsync("Hi", CancellationToken.None);

        Assert.Equal("http://localhost:11434/v1/chat/completions", capturedUrl);
        Assert.Contains("qwen2.5:7b", capturedBody);
        Assert.Equal("Hello from custom endpoint", reply);
    }

    [Fact]
    public async Task GroqWhisperSttProvider_SendsMultipartAndRotatesOn429()
    {
        var store = new DpapiSecretStore(Path.Combine(_tempDir, "secrets"));
        var logger = new StructuredFileLogger(Path.Combine(_tempDir, "logs"));
        var pool = new ApiKeyPool("groq", store, logger);
        await pool.SaveKeysAsync(["gsk_rate_limited", "gsk_healthy_key"]);

        var handler = new StubHttpHandler(req =>
        {
            var auth = req.Headers.Authorization?.Parameter;
            if (auth == "gsk_rate_limited")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            }

            return Task.FromResult(JsonOk(new { text = "open sampleapp project" }));
        });

        var cfg = new ProviderConfig { SttModelId = "whisper-large-v3-turbo", SttLanguage = "en" };
        var stt = new GroqWhisperSttProvider(new HttpClient(handler), pool, () => cfg);
        var wav = WindowsAudioRecorder.WrapPcmAsWav(new byte[3200]);

        var text = await stt.TranscribeAudioBytesAsync(wav, CancellationToken.None);
        Assert.Equal("open sampleapp project", text);
    }

    [Fact]
    public async Task CartesiaTtsProvider_SendsVersionHeader_ListsVoices_AndSynthesizesWav()
    {
        var store = new DpapiSecretStore(Path.Combine(_tempDir, "secrets"));
        var logger = new StructuredFileLogger(Path.Combine(_tempDir, "logs"));
        var pool = new ApiKeyPool("cartesia", store, logger);
        await pool.SaveKeysAsync(["sk_car_valid_123456"]);

        string? capturedVersionHeader = null;
        var fakeWav = WindowsAudioRecorder.WrapPcmAsWav(new byte[1024]);

        var handler = new StubHttpHandler(req =>
        {
            capturedVersionHeader = req.Headers.GetValues("Cartesia-Version").FirstOrDefault();
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/voices")
            {
                return Task.FromResult(JsonOk(new[]
                {
                    new { id = "v-1", name = "Barbershop Man", language = "en", description = "Warm" }
                }));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(fakeWav)
            });
        });

        var cfg = new ProviderConfig { TtsModelId = "sonic-3.6", TtsVoiceId = "v-1", CartesiaVersion = "2026-08-14" };
        var tts = new CartesiaTtsProvider(new HttpClient(handler), pool, () => cfg);

        var voices = await tts.ListVoicesAsync();
        Assert.Single(voices);
        Assert.Equal("v-1", voices[0].Id);
        Assert.Equal("2026-08-14", capturedVersionHeader);

        var synthesized = await tts.SynthesizeWavAsync("Test audio", CancellationToken.None);
        Assert.Equal(fakeWav.Length, synthesized.Length);
    }

    [Fact]
    public async Task HeadlessWebSearchProvider_ParsesDuckDuckGoHtml_AndBlocksCaptchaPages()
    {
        var sampleHtml = """
            <html><body>
              <a class="result__a" href="//duckduckgo.com/l/?uddg=https%3A%2F%2Fplaywright.dev%2Fdotnet%2F">Playwright for .NET</a>
              <a class="result__snippet">Official Playwright .NET docs.</a>
            </body></html>
            """;

        var parsed = HeadlessWebSearchProvider.ParseDuckDuckGoHtml(sampleHtml, 5);
        Assert.Single(parsed);
        Assert.Equal("https://playwright.dev/dotnet/", parsed[0].Url);
        Assert.Equal("Playwright for .NET", parsed[0].Title);

        var liteHtml = """
            <table><tr>
              <td><a rel="nofollow" href="//duckduckgo.com/l/?uddg=https%3A%2F%2Flearn.microsoft.com%2Fdotnet" class='result-link'>Microsoft .NET Docs</a></td>
            </tr><tr>
              <td class='result-snippet'>Official documentation for .NET.</td>
            </tr></table>
            """;
        var parsedLite = HeadlessWebSearchProvider.ParseDuckDuckGoLite(liteHtml, 5);
        Assert.Single(parsedLite);
        Assert.Equal("https://learn.microsoft.com/dotnet", parsedLite[0].Url);
        Assert.Equal("Microsoft .NET Docs", parsedLite[0].Title);
        Assert.Equal("Official documentation for .NET.", parsedLite[0].Snippet);

        var captchaHandler = new StubHttpHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html><div class='cf-turnstile'>Verify human</div></html>", Encoding.UTF8, "text/html")
        }));

        var web = new HeadlessWebSearchProvider(new HttpClient(captchaHandler), () => new ProviderConfig());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            web.FetchReadablePageAsync("https://example.com/protected", CancellationToken.None));
    }

    [Fact]
    public async Task AgentRuntime_AssemblesContextIntoInjectedModel_AndRecoversOnProviderFailure()
    {
        var runtime = new AgentRuntime(new AppDataPaths(_tempDir));
        await runtime.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        await runtime.Store.SaveWorkspaceAsync(new Workspace
        {
            Id = "ws-sample",
            Name = "SampleApp",
            Kind = WorkspaceKind.Project,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });
        await runtime.Store.SaveDecisionAsync(new DecisionRecord
        {
            Id = "dec-1",
            WorkspaceId = "ws-sample",
            Title = "Auth Flow",
            Decision = "Use OAuth PKCE",
            Rationale = "Native desktop security",
            CreatedAtUtc = now
        });

        var fakeModel = new CapturingFakeModelProvider("Using PKCE per workspace decision.");
        runtime.ModelProvider = fakeModel;

        await runtime.BeginFreshSessionAsync(InteractionMode.Ask);
        var reply = await runtime.SubmitTextInputAsync("What did we decide for SampleApp?");

        Assert.Contains("Use OAuth PKCE", fakeModel.LastPrompt);
        Assert.Equal("Using PKCE per workspace decision.", reply.ResponseText);
        Assert.Equal(AgentRuntimeState.Idle, runtime.StateMachine.CurrentState);

        // Provider failure transitions cleanly back to Idle without hanging UI
        runtime.ModelProvider = new ThrowingModelProvider();
        await Assert.ThrowsAsync<HttpRequestException>(() => runtime.SubmitTextInputAsync("Trigger outage"));
        Assert.Equal(AgentRuntimeState.Idle, runtime.StateMachine.CurrentState);
    }

    [Fact]
    public async Task WebSearch_PrefersTavilyAndBrave_FallsBackAutomatically_AndTestsPerProvider()
    {
        var store = new DpapiSecretStore(Path.Combine(_tempDir, "secrets"));
        var logger = new StructuredFileLogger(Path.Combine(_tempDir, "logs"));
        var tavilyPool = new ApiKeyPool("tavily_keys", store, logger);
        var bravePool = new ApiKeyPool("brave_keys", store, logger);
        await tavilyPool.SaveKeysAsync(["tvly-rate-limited-123456"]);
        await bravePool.SaveKeysAsync(["BSA-healthy-brave-key-987654"]);

        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.Host.Contains("tavily.com"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            }

            if (req.RequestUri.Host.Contains("search.brave.com"))
            {
                return Task.FromResult(JsonOk(new
                {
                    web = new
                    {
                        results = new[]
                        {
                            new { title = "Brave Result", url = "https://example.org/brave", description = "Clean Brave fallback snippet" }
                        }
                    }
                }));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        });

        var cfg = new ProviderConfig { SearchEngine = "Auto" };
        var search = new HeadlessWebSearchProvider(new HttpClient(handler), () => cfg, tavilyPool, bravePool);

        var report = await search.SearchWithReportAsync("dotnet", 3, CancellationToken.None);
        Assert.Single(report.Results);
        Assert.Equal("Brave", report.UsedEngine);
        Assert.Equal("Brave Result", report.Results[0].Title);
        Assert.Contains("Switched to Brave", report.FriendlyNotice);

        var checks = await search.TestAllProvidersAsync("dotnet", CancellationToken.None);
        Assert.Equal(4, checks.Count);
        Assert.False(checks.First(c => c.Provider == "Tavily").Passed);
        Assert.True(checks.First(c => c.Provider == "Brave").Passed);
        Assert.True(checks.First(c => c.Provider == "SearXNG").Skipped);
        Assert.False(checks.First(c => c.Provider == "DuckDuckGo").Passed);
    }

    [Fact]
    public async Task KeyImportService_ImportsDotEnvAndJson_AndRemoveKeyWorks()
    {
        var store = new DpapiSecretStore(Path.Combine(_tempDir, "secrets"));
        var logger = new StructuredFileLogger(Path.Combine(_tempDir, "logs"));
        var pools = new Dictionary<ManagedKeyProvider, ApiKeyPool>
        {
            [ManagedKeyProvider.Llm] = new("llm_keys", store, logger),
            [ManagedKeyProvider.Groq] = new("groq_stt_keys", store, logger),
            [ManagedKeyProvider.Cartesia] = new("cartesia_tts_keys", store, logger),
            [ManagedKeyProvider.Tavily] = new("tavily_keys", store, logger),
            [ManagedKeyProvider.Brave] = new("brave_keys", store, logger)
        };

        Directory.CreateDirectory(_tempDir);
        var envPath = Path.Combine(_tempDir, "keys.env");
        await File.WriteAllTextAsync(envPath, """
            OPENAI_API_KEY="sk-llm-abcdef123456"
            GROQ_API_KEY=gsk_groqkey1234567890
            TAVILY_API_KEY=tvly-tavilykey123456
            """);

        var envSummary = await KeyImportService.ImportFromFileAsync(envPath, pools);
        Assert.Equal(3, envSummary.TotalImported);
        Assert.Single(await pools[ManagedKeyProvider.Tavily].GetMaskedKeysAsync());

        var jsonPath = Path.Combine(_tempDir, "keys.json");
        await File.WriteAllTextAsync(jsonPath, """
            {
              "brave": ["BSA1234567890abcdef", "BSA0987654321fedcba"],
              "cartesia_api_key": "sk_car_cartesiakey9999"
            }
            """);

        var jsonSummary = await KeyImportService.ImportFromFileAsync(jsonPath, pools);
        Assert.Equal(3, jsonSummary.TotalImported);
        Assert.Equal(2, (await pools[ManagedKeyProvider.Brave].LoadKeysAsync()).Count);

        var removed = await pools[ManagedKeyProvider.Brave].RemoveKeyAtAsync(0);
        Assert.True(removed);
        var remaining = await pools[ManagedKeyProvider.Brave].GetMaskedKeysAsync();
        Assert.Single(remaining);
        Assert.Equal("BSA0...dcba", remaining[0]);
    }

    [Fact]
    public async Task MultiLlmProfiles_IsolateKeysPerProfile_NormalizeGroqUrl_AndSurfaceErrorDetail()
    {
        var handler = new StubHttpHandler(req =>
        {
            var auth = req.Headers.Authorization?.Parameter;
            if (req.RequestUri!.Host == "api.groq.com")
            {
                if (req.RequestUri.AbsolutePath != "/openai/v1/chat/completions")
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("""{"error":{"message":"The model 'bad-model' does not exist"}}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(JsonOk(new
            {
                choices = new[] { new { message = new { content = $"replied-with-{auth}" } } }
            }));
        });

        var runtime = new AgentRuntime(new AppDataPaths(_tempDir), new HttpClient(handler));
        await runtime.InitializeAsync();

        var groqProfile = new LlmProviderProfile
        {
            Id = "groq",
            Name = "Groq LLM",
            BaseUrl = "https://api.groq.com", // Deliberately omitted /openai/v1 to test normalization
            ModelId = "bad-model"
        };
        var openAiProfile = new LlmProviderProfile
        {
            Id = "openai",
            Name = "OpenAI",
            BaseUrl = "https://api.openai.com/v1",
            ModelId = "gpt-4o-mini"
        };

        await runtime.SaveLlmProfileAsync(groqProfile, setActive: true);
        await runtime.GetLlmKeyPool("groq").SaveKeysAsync(["gsk_groq_1111"]);

        await runtime.SaveLlmProfileAsync(openAiProfile, setActive: false);
        await runtime.GetLlmKeyPool("openai").SaveKeysAsync(["sk_openai_2222"]);

        Assert.Equal("https://api.groq.com/openai/v1", runtime.CurrentProviderConfig.LlmBaseUrl);

        await runtime.BeginFreshSessionAsync(InteractionMode.Ask);
        var ex = await Assert.ThrowsAsync<ProviderHttpException>(() => runtime.SubmitTextInputAsync("hi"));
        Assert.Contains("bad-model", ex.Message);

        // Switch active profile -> uses OpenAI key pool instead of Groq's
        await runtime.SetActiveLlmProfileAsync("openai");
        var reply = await runtime.SubmitTextInputAsync("hi again");
        Assert.Equal("replied-with-sk_openai_2222", reply.ResponseText);
    }

    [Fact]
    public void WaveOutAudioPlayer_ExtractsPcmFromStreamingRiffHeader()
    {
        var wav = WindowsAudioRecorder.WrapPcmAsWav(new byte[] { 1, 2, 3, 4, 5, 6 });
        // Simulate Cartesia streaming placeholder 0xFFFFFFFF in RIFF & data chunk sizes
        BitConverter.GetBytes(0xFFFFFFFFu).CopyTo(wav, 4);
        BitConverter.GetBytes(0xFFFFFFFFu).CopyTo(wav, 40);

        Assert.True(WaveOutAudioPlayer.TryExtractPcmPayload(wav, out var sr, out var ch, out var bps, out var pcm));
        Assert.Equal(16000, sr);
        Assert.Equal((short)1, ch);
        Assert.Equal((short)16, bps);
        Assert.Equal(6, pcm.Length);
    }

    [Fact]
    public void SpokenSummaryExtraction_StripsTagForVisual_AndCondensesTablesWhenAbsent()
    {
        var withTag = "## Comparison\n| A | B |\n|---|---|\n| 1 | 2 |\n\n<spoken_summary>Option A is faster overall.</spoken_summary>";
        AgentRuntime.ExtractVisualAndSpokenText(withTag, out var visual1, out var spoken1);
        Assert.DoesNotContain("<spoken_summary>", visual1);
        Assert.Contains("| A | B |", visual1);
        Assert.Equal("Option A is faster overall.", spoken1);

        var rawTableAndLinks = "## Guide\nHere is a clean breakdown. Check [Docs](https://learn.microsoft.com/en-us/dotnet) for details.\n\n| Item | Status |\n|---|---|\n| Build | Ready |\n\n- Step one completed cleanly\n- Step two verified\n- Step three ready";
        AgentRuntime.ExtractVisualAndSpokenText(rawTableAndLinks, out var visual2, out var spoken2);
        Assert.Contains("| Item | Status |", visual2);
        Assert.DoesNotContain("| Item |", spoken2);
        Assert.DoesNotContain("https://", spoken2);
        Assert.Contains("in the chat", spoken2);
    }

    private static HttpResponseMessage JsonOk(object obj) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(obj), Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _fn;
        public StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => _fn(request);
    }

    private sealed class CapturingFakeModelProvider : IModelProvider
    {
        private readonly string _reply;
        public string LastPrompt { get; private set; } = string.Empty;
        public string ProviderId => "fake";
        public ProviderCapabilities Capabilities => new(false, false, false, false, 4096);
        public CapturingFakeModelProvider(string reply) => _reply = reply;
        public Task<string> CompleteAsync(string prompt, CancellationToken cancellationToken)
        {
            LastPrompt = prompt;
            return Task.FromResult(_reply);
        }
    }

    private sealed class ThrowingModelProvider : IModelProvider
    {
        public string ProviderId => "throwing";
        public ProviderCapabilities Capabilities => new(false, false, false, false, 4096);
        public Task<string> CompleteAsync(string prompt, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Simulated provider outage");
    }
}
