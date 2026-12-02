using System.Text.Json;
using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Core.Tools;
using PersonalPcAgent.Execution;
using PersonalPcAgent.Runtime;
using PersonalPcAgent.Security;

namespace PersonalPcAgent.Tests;

public sealed class SecurityAndBrokerTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "PersonalPcAgentTests_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void SensitiveDataRedactor_StripsTokensAndKeys()
    {
        var raw = "Authorization: Bearer my-secret-jwt-12345 api_key=sk-proj1234567890abcdef123456 password=superpass";
        var redacted = SensitiveDataRedactor.Redact(raw);

        Assert.DoesNotContain("my-secret-jwt-12345", redacted);
        Assert.DoesNotContain("sk-proj1234567890abcdef123456", redacted);
        Assert.DoesNotContain("superpass", redacted);
        Assert.Contains("[REDACTED]", redacted);
    }

    [Fact]
    public void StructuredFileLogger_RedactsSecretsWrittenToDisk()
    {
        var logsDir = Path.Combine(_tempDir, "logs");
        var logger = new StructuredFileLogger(logsDir);

        logger.Info("Test", "Using token Bearer secret_abc_999", new Dictionary<string, object?>
        {
            ["api_key"] = "sk-12345678901234567890"
        });

        var logFiles = Directory.GetFiles(logsDir, "*.jsonl");
        Assert.Single(logFiles);
        var content = File.ReadAllText(logFiles[0]);
        Assert.DoesNotContain("secret_abc_999", content);
        Assert.DoesNotContain("sk-12345678901234567890", content);
        Assert.Contains("[REDACTED]", content);
    }

    [Fact]
    public async Task ExecutionBroker_RejectsMalformedArguments_AndDeniesOutOfScopePaths()
    {
        var rootPath = Path.Combine(_tempDir, "approved");
        var outsidePath = Path.Combine(_tempDir, "outside");
        Directory.CreateDirectory(rootPath);
        Directory.CreateDirectory(outsidePath);

        var registry = new ToolRegistry();
        registry.Register(new FakeReadFileTool());

        var approvedRoots = new List<WorkspaceRoot>
        {
            new()
            {
                Id = "r1",
                WorkspaceId = "w1",
                CanonicalPath = rootPath,
                RegisteredAtUtc = DateTimeOffset.UtcNow
            }
        };

        var logger = new StructuredFileLogger(Path.Combine(_tempDir, "logs"));
        var broker = new ExecutionBroker(registry, new DefaultPolicyEngine(), (_, _) => Task.FromResult<IReadOnlyList<WorkspaceRoot>>(approvedRoots), logger);

        // 1. Missing required argument
        var missingArgResult = await broker.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "op1",
            ToolName = "fs.read_test",
            SessionId = "s1",
            WorkspaceId = "w1",
            Arguments = new Dictionary<string, JsonElement>()
        }, CancellationToken.None);

        Assert.False(missingArgResult.Succeeded);
        Assert.Equal("INVALID_ARGUMENTS", missingArgResult.ErrorCode);

        // 2. Outside root path
        var outsideFile = Path.Combine(outsidePath, "notes.txt");
        var outsideResult = await broker.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "op2",
            ToolName = "fs.read_test",
            SessionId = "s1",
            WorkspaceId = "w1",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["path"] = JsonSerializer.SerializeToElement(outsideFile)
            }
        }, CancellationToken.None);

        Assert.False(outsideResult.Succeeded);
        Assert.Equal("PATH_DENIED", outsideResult.ErrorCode);

        // 3. Excluded .env inside approved root
        var envFile = Path.Combine(rootPath, ".env");
        var envResult = await broker.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "op3",
            ToolName = "fs.read_test",
            SessionId = "s1",
            WorkspaceId = "w1",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["path"] = JsonSerializer.SerializeToElement(envFile)
            }
        }, CancellationToken.None);

        Assert.False(envResult.Succeeded);
        Assert.Equal("PATH_DENIED", envResult.ErrorCode);

        // 4. Valid file inside approved root
        var validFile = Path.Combine(rootPath, "readme.md");
        var validResult = await broker.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "op4",
            ToolName = "fs.read_test",
            SessionId = "s1",
            WorkspaceId = "w1",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["path"] = JsonSerializer.SerializeToElement(validFile)
            }
        }, CancellationToken.None);

        Assert.True(validResult.Succeeded);
        Assert.True(validResult.Verification.Verified);
    }

    [Fact]
    public void PolicyEngine_BlocksPrivilegedActions_AndRequiresApprovalForMutations()
    {
        var policy = new DefaultPolicyEngine();

        var privDef = new ToolDefinition
        {
            Name = "sys.elevate",
            Purpose = "Privileged test",
            PermissionClass = ToolPermissionClass.PrivilegedSystemChanging,
            SideEffectClass = ToolSideEffectClass.ExternalOrDestructive,
            VerificationMethod = "None"
        };

        var privDecision = policy.Evaluate(privDef, new ToolInvocationRequest
        {
            OperationId = "op1",
            ToolName = "sys.elevate",
            SessionId = "s1",
            Arguments = new Dictionary<string, JsonElement>(),
            ExplicitUserApprovalGranted = true
        }, []);

        Assert.False(privDecision.IsAllowed);
        Assert.Equal("PRIVILEGED_ACTION_DISABLED", privDecision.DeniedErrorCode);

        var writeDef = new ToolDefinition
        {
            Name = "fs.write",
            Purpose = "Write file",
            PermissionClass = ToolPermissionClass.ReversibleLocalMutation,
            SideEffectClass = ToolSideEffectClass.LocalMutation,
            VerificationMethod = "Hash"
        };

        var unapproved = policy.Evaluate(writeDef, new ToolInvocationRequest
        {
            OperationId = "op2",
            ToolName = "fs.write",
            SessionId = "s1",
            Arguments = new Dictionary<string, JsonElement>(),
            ExplicitUserApprovalGranted = false
        }, []);

        Assert.False(unapproved.IsAllowed);
        Assert.True(unapproved.RequiresUserApproval);
    }

    [Fact]
    public async Task DpapiSecretStore_EncryptsAndRoundTripsSecret()
    {
        var store = new DpapiSecretStore(Path.Combine(_tempDir, "secrets"));
        await store.SaveSecretAsync("openai_key", "sk-test-secret-value");

        var files = Directory.GetFiles(Path.Combine(_tempDir, "secrets"));
        Assert.Single(files);
        var rawBytes = await File.ReadAllTextAsync(files[0]);
        Assert.DoesNotContain("sk-test-secret-value", rawBytes);

        var loaded = await store.ReadSecretAsync("openai_key");
        Assert.Equal("sk-test-secret-value", loaded);
    }

    private sealed class FakeReadFileTool : IToolHandler
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name = "fs.read_test",
            Purpose = "Read test file",
            InputParameters = [new ToolParameterSpec("path", "string", true, "File path")],
            PermissionClass = ToolPermissionClass.ReadOnlyApprovedScope,
            SideEffectClass = ToolSideEffectClass.LocalReadOnly,
            VerificationMethod = "Verified",
            Maturity = ToolMaturity.Supported
        };

        public Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolExecutionResult
            {
                OperationId = request.OperationId,
                ToolName = Definition.Name,
                Succeeded = true,
                OutputJson = "{}",
                Verification = new VerificationOutcome(true, "Read verified")
            });
    }
}
