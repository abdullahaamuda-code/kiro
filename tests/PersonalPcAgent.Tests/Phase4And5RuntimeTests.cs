using System.Net;
using System.Text;
using System.Text.Json;
using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Core.States;
using PersonalPcAgent.Core.Tools;
using PersonalPcAgent.Execution;
using PersonalPcAgent.Memory;
using PersonalPcAgent.Providers;
using PersonalPcAgent.Runtime;
using PersonalPcAgent.Security;

namespace PersonalPcAgent.Tests;

public sealed class Phase4And5RuntimeTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "PersonalPcAgentP45Tests_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ApprovalGate_BlocksBrokerExecution_UntilResolved_ApprovedAndDenied()
    {
        var runtime = new AgentRuntime(new AppDataPaths(_tempDir));
        await runtime.InitializeAsync();

        var rootDir = Path.Combine(_tempDir, "ws-root");
        Directory.CreateDirectory(rootDir);

        await runtime.Store.SaveWorkspaceAsync(new Workspace
        {
            Id = "ws-1",
            Name = "Demo",
            Kind = WorkspaceKind.Project,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
        await runtime.RegisterWorkspaceRootAsync("ws-1", rootDir, permissionProfile: "ReadWrite");
        var session = await runtime.BeginFreshSessionAsync(InteractionMode.Do);

        var requestedTcs = new TaskCompletionSource<ApprovalRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.ApprovalRequested += (_, req) => requestedTcs.TrySetResult(req);

        var targetFile = Path.Combine(rootDir, "notes.txt");
        var execTask = runtime.Broker.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "op-create-1",
            ToolName = "fs.create_file",
            SessionId = session.Id,
            WorkspaceId = "ws-1",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["path"] = JsonSerializer.SerializeToElement(targetFile),
                ["content"] = JsonSerializer.SerializeToElement("hello kiro")
            }
        }, CancellationToken.None);

        var approvalReq = await requestedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("fs.create_file", approvalReq.ToolName);
        Assert.Equal(ToolPermissionClass.ReversibleLocalMutation, approvalReq.RiskLevel);
        Assert.True(approvalReq.CanApproveForSession);
        Assert.Equal(AgentRuntimeState.AwaitingApproval, runtime.StateMachine.CurrentState);
        Assert.False(execTask.IsCompleted);
        Assert.False(File.Exists(targetFile));

        // Deny first -> blocked cleanly without writing file
        Assert.True(await runtime.ResolveApprovalAsync(approvalReq.ApprovalId, approved: false, allowForSession: false));
        var deniedResult = await execTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(deniedResult.Succeeded);
        Assert.Equal("APPROVAL_DENIED", deniedResult.ErrorCode);
        Assert.False(File.Exists(targetFile));

        // Second attempt -> approve for session -> executes and caches narrow session grant
        var requestedTcs2 = new TaskCompletionSource<ApprovalRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.ApprovalRequested += (_, req) => requestedTcs2.TrySetResult(req);

        var execTask2 = runtime.Broker.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "op-create-2",
            ToolName = "fs.create_file",
            SessionId = session.Id,
            WorkspaceId = "ws-1",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["path"] = JsonSerializer.SerializeToElement(targetFile),
                ["content"] = JsonSerializer.SerializeToElement("hello kiro")
            }
        }, CancellationToken.None);

        var approvalReq2 = await requestedTcs2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await runtime.ResolveApprovalAsync(approvalReq2.ApprovalId, approved: true, allowForSession: true));
        var approvedResult = await execTask2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(approvedResult.Succeeded);
        Assert.True(approvedResult.Verification.Verified);
        Assert.Equal("hello kiro", await File.ReadAllTextAsync(targetFile));

        // Third attempt in same session & directory -> uses session grant without blocking
        var secondFile = Path.Combine(rootDir, "notes2.txt");
        var execTask3 = await runtime.Broker.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "op-create-3",
            ToolName = "fs.create_file",
            SessionId = session.Id,
            WorkspaceId = "ws-1",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["path"] = JsonSerializer.SerializeToElement(secondFile),
                ["content"] = JsonSerializer.SerializeToElement("second note")
            }
        }, CancellationToken.None);
        Assert.True(execTask3.Succeeded);
        Assert.True(File.Exists(secondFile));
    }

    [Fact]
    public async Task ApprovalGate_HandlesTimeoutAndCancellationCleanly_AndNeverCachesExternalActions()
    {
        var registry = new ToolRegistry();
        var mockBrowser = new FakeBrowserAdapter();
        registry.Register(new BrowserClickToolHandler(mockBrowser));

        var gate = new RuntimeApprovalGate();
        var logger = new StructuredFileLogger(Path.Combine(_tempDir, "logs"));
        var broker = new ExecutionBroker(
            registry,
            new DefaultPolicyEngine(),
            (_, _) => Task.FromResult<IReadOnlyList<WorkspaceRoot>>([]),
            logger,
            gate,
            approvalTimeout: TimeSpan.FromMilliseconds(120));

        // 1. Timeout when no user response arrives
        var timeoutResult = await broker.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "op-timeout",
            ToolName = "browser.click",
            SessionId = "s1",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["selector"] = JsonSerializer.SerializeToElement("#submit")
            }
        }, CancellationToken.None);

        Assert.False(timeoutResult.Succeeded);
        Assert.Equal("APPROVAL_TIMEOUT", timeoutResult.ErrorCode);
        Assert.Equal(0, mockBrowser.ClickCalls);

        // 2. ExternallyVisibleOrSensitive never allows session caching even if allowForSession=true
        var gateRequests = new List<ApprovalRequest>();
        var gate2 = new RuntimeApprovalGate(onRequested: r =>
        {
            gateRequests.Add(r);
            _ = Task.Run(() => gate.Resolve(r.ApprovalId, approved: true, allowForSession: true));
        });
        var broker2 = new ExecutionBroker(
            registry,
            new DefaultPolicyEngine(),
            (_, _) => Task.FromResult<IReadOnlyList<WorkspaceRoot>>([]),
            logger,
            new RuntimeApprovalGate(onRequested: r =>
            {
                gateRequests.Add(r);
            }),
            approvalTimeout: TimeSpan.FromSeconds(2));

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var cancelResult = await broker2.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "op-cancel",
            ToolName = "browser.click",
            SessionId = "s1",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["selector"] = JsonSerializer.SerializeToElement("#submit")
            }
        }, cts.Token);

        Assert.False(cancelResult.Succeeded);
        Assert.Equal("APPROVAL_CANCELLED", cancelResult.ErrorCode);
        Assert.Single(gateRequests);
        Assert.False(gateRequests[0].CanApproveForSession);
    }

    [Fact]
    public async Task FileSystemTools_EnforceReadOnlyRoots_ExcludeRules_ConcurrentEditCheck_AndPathDenial()
    {
        var runtime = new AgentRuntime(new AppDataPaths(_tempDir));
        await runtime.InitializeAsync();

        var rootDir = Path.Combine(_tempDir, "project");
        var privateDir = Path.Combine(rootDir, "private");
        var outsideDir = Path.Combine(_tempDir, "outside");
        Directory.CreateDirectory(privateDir);
        Directory.CreateDirectory(outsideDir);

        var visibleFile = Path.Combine(rootDir, "app.cs");
        var secretFile = Path.Combine(privateDir, "tokens.txt");
        var outsideFile = Path.Combine(outsideDir, "secret.txt");
        await File.WriteAllTextAsync(visibleFile, "Console.WriteLine(\"v1\");");
        await File.WriteAllTextAsync(secretFile, "sk-1234567890abcdef1234567890");
        await File.WriteAllTextAsync(outsideFile, "outside");

        await runtime.Store.SaveWorkspaceAsync(new Workspace
        {
            Id = "ws-ro",
            Name = "ReadOnlyProj",
            Kind = WorkspaceKind.Project,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
        await runtime.RegisterWorkspaceRootAsync(
            "ws-ro",
            rootDir,
            permissionProfile: "ReadOnly",
            excludeRules: ["private/**", "*.secret"]);

        // 1. ReadOnly root allows list, read, and search while omitting excluded files
        var listRes = await runtime.Broker.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "fs-1",
            ToolName = "fs.list_directory",
            SessionId = "s1",
            WorkspaceId = "ws-ro",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["recursive"] = JsonSerializer.SerializeToElement(true)
            }
        }, CancellationToken.None);
        Assert.True(listRes.Succeeded);
        Assert.Contains("app.cs", listRes.OutputJson);
        Assert.DoesNotContain("tokens.txt", listRes.OutputJson);

        var readRes = await runtime.Broker.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "fs-2",
            ToolName = "fs.read_file",
            SessionId = "s1",
            WorkspaceId = "ws-ro",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["path"] = JsonSerializer.SerializeToElement(visibleFile)
            }
        }, CancellationToken.None);
        Assert.True(readRes.Succeeded);
        Assert.Contains("Console.WriteLine", readRes.OutputJson);

        // 2. Excluded path inside root and outside path are both denied
        var deniedExcluded = await runtime.Broker.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "fs-3",
            ToolName = "fs.read_file",
            SessionId = "s1",
            WorkspaceId = "ws-ro",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["path"] = JsonSerializer.SerializeToElement(secretFile)
            }
        }, CancellationToken.None);
        Assert.False(deniedExcluded.Succeeded);
        Assert.Equal("PATH_DENIED", deniedExcluded.ErrorCode);

        var deniedOutside = await runtime.Broker.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "fs-4",
            ToolName = "fs.read_file",
            SessionId = "s1",
            WorkspaceId = "ws-ro",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["path"] = JsonSerializer.SerializeToElement(outsideFile)
            }
        }, CancellationToken.None);
        Assert.False(deniedOutside.Succeeded);
        Assert.Equal("PATH_DENIED", deniedOutside.ErrorCode);

        // 3. ReadOnly root denies fs.create_file and fs.edit_file with READ_ONLY_ROOT
        var deniedWrite = await runtime.Broker.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "fs-5",
            ToolName = "fs.create_file",
            SessionId = "s1",
            WorkspaceId = "ws-ro",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["path"] = JsonSerializer.SerializeToElement(Path.Combine(rootDir, "new.txt")),
                ["content"] = JsonSerializer.SerializeToElement("abc")
            }
        }, CancellationToken.None);
        Assert.False(deniedWrite.Succeeded);
        Assert.Equal("READ_ONLY_ROOT", deniedWrite.ErrorCode);

        // 4. ReadWrite root with stale expectedSha256 detects concurrent modification
        await runtime.Store.SaveWorkspaceAsync(new Workspace
        {
            Id = "ws-rw",
            Name = "ReadWriteProj",
            Kind = WorkspaceKind.Project,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
        await runtime.RegisterWorkspaceRootAsync("ws-rw", rootDir, permissionProfile: "ReadWrite");
        runtime.ApprovalRequested += (_, r) => _ = runtime.ResolveApprovalAsync(r.ApprovalId, approved: true, allowForSession: false);

        var staleEdit = await runtime.Broker.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "fs-6",
            ToolName = "fs.edit_file",
            SessionId = "s1",
            WorkspaceId = "ws-rw",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["path"] = JsonSerializer.SerializeToElement(visibleFile),
                ["oldText"] = JsonSerializer.SerializeToElement("v1"),
                ["newText"] = JsonSerializer.SerializeToElement("v2"),
                ["expectedSha256"] = JsonSerializer.SerializeToElement("deadbeef")
            }
        }, CancellationToken.None);
        Assert.False(staleEdit.Succeeded);
        Assert.Equal("CONCURRENT_MODIFICATION", staleEdit.ErrorCode);
    }

    [Fact]
    public async Task TaskProgress_AndStagePrefixes_EmitDuringToolLoop_AndOnDemandCaptureNeverRunsSilently()
    {
        var callCount = 0;
        var handler = new StubHttpHandler(_ =>
        {
            callCount++;
            if (callCount == 1)
            {
                return Task.FromResult(JsonOk(new
                {
                    choices = new[]
                    {
                        new
                        {
                            message = new
                            {
                                role = "assistant",
                                content = (string?)null,
                                tool_calls = new[]
                                {
                                    new
                                    {
                                        id = "call_1",
                                        type = "function",
                                        function = new { name = "web_search", arguments = """{"query":"dotnet 8 wpf","maxResults":2}""" }
                                    }
                                }
                            }
                        }
                    }
                }));
            }

            if (callCount == 2)
            {
                return Task.FromResult(JsonOk(new
                {
                    choices = new[]
                    {
                        new
                        {
                            message = new
                            {
                                role = "assistant",
                                content = "Here are the latest docs.<spoken_summary>I found the official docs in chat.</spoken_summary>"
                            }
                        }
                    }
                }));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var runtime = new AgentRuntime(new AppDataPaths(_tempDir), new HttpClient(handler));
        await runtime.InitializeAsync();
        runtime.SearchProvider = new FakeSearchProvider();
        runtime.ScreenAdapter = new FakeScreenAdapter();

        await runtime.SaveLlmProfileAsync(new LlmProviderProfile
        {
            Id = "test-llm",
            Name = "Test",
            BaseUrl = "http://localhost:9999/v1",
            ModelId = "test-model",
            SupportsToolCalls = true,
            SupportsVision = false
        });

        var stages = new List<string>();
        var progressUpdates = new List<TaskProgressUpdate>();
        var captures = new List<CaptureAttachmentPreview>();

        runtime.StageStatusChanged += (_, s) => stages.Add(s);
        runtime.TaskProgressChanged += (_, p) => progressUpdates.Add(p);
        runtime.CapturePreviewCaptured += (_, c) => captures.Add(c);

        await runtime.BeginFreshSessionAsync(InteractionMode.Ask);
        Assert.Null(runtime.LatestCapturePreview);
        Assert.Empty(captures); // Never silent background capture

        var reply = await runtime.SubmitTextInputAsync("Find dotnet 8 wpf info");
        Assert.Equal("Here are the latest docs.", reply.ResponseText);
        Assert.Equal("I found the official docs in chat.", reply.SpokenText);
        Assert.Contains(stages, s => s.StartsWith("Searching:", StringComparison.Ordinal));
        Assert.Contains(stages, s => s.StartsWith("Reviewing", StringComparison.Ordinal));
        Assert.Contains(progressUpdates, p => p.Phase == "Searching" && !p.IsCompleted);
        Assert.Contains(progressUpdates, p => p.IsCompleted && !p.IsError);
        Assert.Empty(captures);

        // Now trigger explicit on-demand capture
        var preview = await runtime.CaptureScreenshotOnDemandAsync("active_window");
        Assert.NotNull(preview);
        Assert.Single(captures);
        Assert.Equal("Fake Editor", preview.WindowTitle);
        Assert.True(preview.ThumbnailPng.Length > 8);
        Assert.Equal(137, preview.ThumbnailPng[0]); // PNG signature byte 0

        // Vision gating: non-vision model refuses sending screenshot bytes
        var visionReply = await runtime.InspectCapturedScreenshotAsync("What is on screen?");
        Assert.Contains("does not declare vision support", visionReply.ResponseText);
    }

    [Fact]
    public async Task TaskPlan_SupportsPauseResumeCancel_AndCrashSafeRecoveryRefusesBlindReplay()
    {
        var runtime = new AgentRuntime(new AppDataPaths(_tempDir));
        await runtime.InitializeAsync();

        var rootDir = Path.Combine(_tempDir, "task-ws");
        Directory.CreateDirectory(rootDir);
        var fileA = Path.Combine(rootDir, "a.txt");
        await File.WriteAllTextAsync(fileA, "alpha");

        await runtime.Store.SaveWorkspaceAsync(new Workspace
        {
            Id = "ws-t",
            Name = "TaskWorkspace",
            Kind = WorkspaceKind.Project,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
        await runtime.RegisterWorkspaceRootAsync("ws-t", rootDir, "ReadWrite");
        await runtime.BeginFreshSessionAsync(InteractionMode.Work);

        // 1. Pause/Resume via TaskOrchestrator
        var stepUpdates = new List<TaskProgressUpdate>();
        runtime.TaskProgressChanged += (_, u) => stepUpdates.Add(u);

        // Request pause as soon as step 1 starts
        runtime.TaskProgressChanged += (_, u) =>
        {
            if (u.TaskId == "plan-pause-1" && u.StepIndex == 1 && !u.IsCompleted)
            {
                _ = runtime.PauseTaskAsync("plan-pause-1");
            }
        };

        var plan = new TaskPlan(
            TaskId: "plan-pause-1",
            Title: "Two-step inspect",
            OriginalInstruction: "List and read file",
            PrimaryWorkspaceId: "ws-t",
            Steps:
            [
                new TaskPlanStepSpec("List workspace", "fs.list_directory", new Dictionary<string, JsonElement>()),
                new TaskPlanStepSpec("Read a.txt", "fs.read_file", new Dictionary<string, JsonElement>
                {
                    ["path"] = JsonSerializer.SerializeToElement(fileA)
                })
            ]);

        var paused = await runtime.StartTaskPlanAsync(plan);
        Assert.Equal(AgentTaskStatus.Paused, paused.Status);

        var stepsAfterPause = await runtime.GetTaskStepsAsync("plan-pause-1");
        Assert.Equal(TaskStepStatus.Completed, stepsAfterPause[0].Status);
        Assert.Equal(TaskStepStatus.Planned, stepsAfterPause[1].Status);

        var resumed = await runtime.ResumeTaskAsync("plan-pause-1");
        Assert.NotNull(resumed);
        Assert.Equal(AgentTaskStatus.Completed, resumed.Status);
        var stepsAfterResume = await runtime.GetTaskStepsAsync("plan-pause-1");
        Assert.All(stepsAfterResume, s => Assert.Equal(TaskStepStatus.Completed, s.Status));

        // 2. Crash-safe recovery: simulate a task that crashed mid-step (Status = Running, Step = Executing)
        var now = DateTimeOffset.UtcNow;
        await runtime.Store.SaveTaskAsync(new TaskRecord
        {
            Id = "plan-crashed",
            Title = "Interrupted write",
            OriginalInstruction = "Create file",
            Status = AgentTaskStatus.Running,
            PrimaryWorkspaceId = "ws-t",
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });
        await runtime.Store.SaveTaskStepAsync(new TaskStep
        {
            Id = "plan-crashed_step_01",
            TaskId = "plan-crashed",
            StepOrder = 1,
            OperationId = "op-crashed-1",
            ToolName = "fs.create_file",
            InputJson = "{}",
            Status = TaskStepStatus.Executing,
            RequiredPermission = "ReversibleLocalMutation",
            StartedAtUtc = now
        });

        var reconciled = await runtime.Tasks.ReconcileInterruptedTasksOnStartupAsync();
        Assert.Contains(reconciled, t => t.Id == "plan-crashed" && t.Status == AgentTaskStatus.UnknownOutcome);

        var crashedSteps = await runtime.GetTaskStepsAsync("plan-crashed");
        Assert.Equal(TaskStepStatus.UnknownOutcome, crashedSteps[0].Status);

        // Attempting ResumeTaskAsync must refuse blind replay
        var resumeBlocked = await runtime.ResumeTaskAsync("plan-crashed");
        Assert.NotNull(resumeBlocked);
        Assert.Equal(AgentTaskStatus.UnknownOutcome, resumeBlocked.Status);

        // 3. Task cancellation preserves completed steps and marks remaining planned steps Cancelled
        var cancelPlan = new TaskPlan(
            TaskId: "plan-cancel-1",
            Title: "Cancel mid-plan",
            OriginalInstruction: "Run two steps then cancel",
            PrimaryWorkspaceId: "ws-t",
            Steps:
            [
                new TaskPlanStepSpec("List workspace", "fs.list_directory", new Dictionary<string, JsonElement>()),
                new TaskPlanStepSpec("Create file (blocks on approval)", "fs.create_file", new Dictionary<string, JsonElement>
                {
                    ["path"] = JsonSerializer.SerializeToElement(Path.Combine(rootDir, "never-created.txt")),
                    ["content"] = JsonSerializer.SerializeToElement("should not write")
                })
            ]);

        var cancelTriggered = false;
        runtime.ApprovalRequested += (_, _) =>
        {
            if (!cancelTriggered)
            {
                cancelTriggered = true;
                _ = runtime.CancelTaskAsync("plan-cancel-1");
            }
        };

        var cancelledTask = await runtime.StartTaskPlanAsync(cancelPlan);
        Assert.Equal(AgentTaskStatus.Cancelled, cancelledTask.Status);
        var cancelledSteps = await runtime.GetTaskStepsAsync("plan-cancel-1");
        Assert.Equal(TaskStepStatus.Completed, cancelledSteps[0].Status);
        Assert.Equal(TaskStepStatus.Cancelled, cancelledSteps[1].Status);
        Assert.False(File.Exists(Path.Combine(rootDir, "never-created.txt")));
    }

    [Fact]
    public async Task SafeAppLaunch_PlaywrightCaptchaBlock_AndProcessAdapter_EnforcePolicyAndRedaction()
    {
        // 1. Safe app launch blocks shells
        Assert.Throws<UnauthorizedAccessException>(() => WindowsAutomationAdapter.ResolveSafeExecutable("powershell.exe"));
        Assert.Throws<UnauthorizedAccessException>(() => WindowsAutomationAdapter.ResolveSafeExecutable("cmd"));
        Assert.Throws<UnauthorizedAccessException>(() => WindowsAutomationAdapter.ResolveSafeExecutable(@"C:\temp\evil.bat"));
        Assert.Equal("notepad.exe", WindowsAutomationAdapter.ResolveSafeExecutable("notepad"));

        // 2. Playwright CAPTCHA detection refuses bypass
        Assert.Throws<InvalidOperationException>(() =>
            PlaywrightBrowserAdapter.ThrowIfCaptchaDetected("<div class='cf-turnstile'>Verify</div>"));
        var wrapped = PlaywrightBrowserAdapter.WrapUntrustedContent("https://example.com", "Example", "Hello");
        Assert.StartsWith("<untrusted_web_content", wrapped);

        // 3. ProcessAdapter runs allowlisted command inside approved root, redacts secrets, and blocks shells
        var runtime = new AgentRuntime(new AppDataPaths(_tempDir));
        await runtime.InitializeAsync();
        var rootDir = Path.Combine(_tempDir, "proc-root");
        Directory.CreateDirectory(rootDir);

        await runtime.Store.SaveWorkspaceAsync(new Workspace
        {
            Id = "ws-p",
            Name = "ProcWs",
            Kind = WorkspaceKind.Project,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
        await runtime.RegisterWorkspaceRootAsync("ws-p", rootDir, "ReadWrite");
        runtime.ApprovalRequested += (_, r) => _ = runtime.ResolveApprovalAsync(r.ApprovalId, approved: true, allowForSession: false);

        var blockedCmd = await runtime.Broker.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "proc-1",
            ToolName = "process.run",
            SessionId = "s1",
            WorkspaceId = "ws-p",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["command"] = JsonSerializer.SerializeToElement("powershell"),
                ["workingDirectory"] = JsonSerializer.SerializeToElement(rootDir)
            }
        }, CancellationToken.None);
        Assert.False(blockedCmd.Succeeded);
        Assert.Equal("POLICY_DENIED", blockedCmd.ErrorCode);

        var okDotnet = await runtime.Broker.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "proc-2",
            ToolName = "process.run",
            SessionId = "s1",
            WorkspaceId = "ws-p",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["command"] = JsonSerializer.SerializeToElement("dotnet"),
                ["workingDirectory"] = JsonSerializer.SerializeToElement(rootDir),
                ["arguments"] = JsonSerializer.SerializeToElement(new[] { "--version" })
            }
        }, CancellationToken.None);
        Assert.True(okDotnet.Succeeded);
        Assert.Contains("\"ExitCode\":0", okDotnet.OutputJson);

        // 4. Redaction: secrets in ProcessAdapter output & TaskStep persistence are redacted
        var procResult = await new ProcessAdapter().RunAllowlistedCommandAsync(
            "dotnet",
            ["--version"],
            rootDir,
            TimeSpan.FromSeconds(10),
            CancellationToken.None);
        Assert.Equal(0, procResult.ExitCode);
        Assert.DoesNotContain("[REDACTED]", procResult.Stdout);

        var redactedStepOutput = SensitiveDataRedactor.Redact("Authorization: Bearer topsecret_12345 api_key=sk-proj1234567890abcdef123456");
        Assert.DoesNotContain("topsecret_12345", redactedStepOutput);
        Assert.DoesNotContain("sk-proj1234567890abcdef123456", redactedStepOutput);
        Assert.Contains("[REDACTED]", redactedStepOutput);
    }

    [Fact]
    public void PngEncoder_ProducesValidPngHeaderAndChunks()
    {
        var bgra = new byte[4 * 4 * 4];
        for (var i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 10;
            bgra[i + 1] = 120;
            bgra[i + 2] = 200;
            bgra[i + 3] = 255;
        }

        var (rgb, w, h) = PngEncoder.ConvertBgraToScaledRgb(bgra, 4, 4, maxWidth: 2);
        Assert.Equal(2, w);
        Assert.Equal(2, h);

        var png = PngEncoder.EncodeRgb(rgb, w, h);
        Assert.True(png.Length > 24);
        Assert.Equal([137, 80, 78, 71, 13, 10, 26, 10], png[..8]);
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

    private sealed class FakeSearchProvider : IStructuredSearchProvider
    {
        public string ProviderId => "fake-search";
        public Task<IReadOnlyList<string>> SearchAsync(string query, int maxResults, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(["[Fake] Result"]);
        public Task<IReadOnlyList<WebSearchResult>> SearchDetailedAsync(string query, int maxResults, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WebSearchResult>>([
                new WebSearchResult("WPF .NET 8 Guide", "https://learn.microsoft.com/dotnet/desktop/wpf", "Official WPF guide.", "FakeEngine", DateTimeOffset.UtcNow)
            ]);
    }

    private sealed class FakeScreenAdapter : IScreenContextAdapter
    {
        public Task<ScreenCaptureResult> CaptureAsync(string scope, CancellationToken ct)
        {
            var png = PngEncoder.EncodeRgb(new byte[2 * 2 * 3], 2, 2);
            return Task.FromResult(new ScreenCaptureResult("att-1", "Fake Editor", 2, 2, png, png, DateTimeOffset.UtcNow));
        }
    }

    private sealed class FakeBrowserAdapter : IBrowserAdapter
    {
        public int ClickCalls { get; private set; }
        public List<(string Url, bool Headless)> Navigations { get; } = [];
        public Task<BrowserPageSnapshot> NavigateAsync(string url, bool headless = true, CancellationToken ct = default)
        {
            Navigations.Add((url, headless));
            return Task.FromResult(new BrowserPageSnapshot(url, "Test", "<untrusted_web_content>ok</untrusted_web_content>", DateTimeOffset.UtcNow));
        }
        public Task<BrowserPageSnapshot> ReadPageAsync(CancellationToken ct) =>
            Task.FromResult(new BrowserPageSnapshot("https://example.com", "Test", "<untrusted_web_content>ok</untrusted_web_content>", DateTimeOffset.UtcNow));
        public Task<BrowserActionResult> ClickAsync(string selectorOrText, CancellationToken ct)
        {
            ClickCalls++;
            return Task.FromResult(new BrowserActionResult(true, "https://example.com", "Test", "Clicked"));
        }
        public Task<BrowserActionResult> FillAsync(string selectorOrLabel, string value, CancellationToken ct) =>
            Task.FromResult(new BrowserActionResult(true, "https://example.com", "Test", "Filled"));
        public Task<BrowserActionResult> CaptureScreenshotAsync(CancellationToken ct) =>
            Task.FromResult(new BrowserActionResult(true, "https://example.com", "Test", "Shot", PngEncoder.EncodeRgb(new byte[12], 2, 2)));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task TryRecoverFolderPermissionAsync_PromptsAndRecoversUserFolder_WhileBlockingSystemPaths()
    {
        var runtime = new AgentRuntime(new AppDataPaths(_tempDir));
        await runtime.InitializeAsync();
        var session = await runtime.BeginFreshSessionAsync(InteractionMode.Do);

        var requests = new List<ApprovalRequest>();
        runtime.ApprovalRequested += (_, req) =>
        {
            requests.Add(req);
            _ = Task.Run(() => runtime.ResolveApprovalAsync(req.ApprovalId, approved: true, allowForSession: false));
        };

        // 1. Unsafe system folder must never trigger a folder-grant prompt
        var sysArgs = new Dictionary<string, JsonElement>
        {
            ["path"] = JsonSerializer.SerializeToElement(@"C:\Windows\System32\test-kiro.txt"),
            ["content"] = JsonSerializer.SerializeToElement("blocked")
        };
        var sysBlocked = new ToolExecutionResult
        {
            OperationId = "op-sys-1",
            Succeeded = false,
            ToolName = "fs.create_file",
            ErrorCode = "PATH_DENIED",
            ErrorMessage = "Blocked",
            Verification = new VerificationOutcome(false, "Blocked")
        };
        var sysRecovered = await runtime.TryRecoverFolderPermissionAsync(
            "fs.create_file",
            sysArgs,
            session,
            sysBlocked,
            "op-sys-1",
            CancellationToken.None);

        Assert.False(sysRecovered.Succeeded);
        Assert.Equal("PATH_DENIED", sysRecovered.ErrorCode);
        Assert.Empty(requests);

        // 2. Unmapped temp/user folder triggers workspace.grant_root, registers ReadWrite root, and succeeds on retry
        var customFolder = Path.Combine(_tempDir, "UserDownloadsSim");
        var customFile = Path.Combine(customFolder, "about_me.txt");
        var userArgs = new Dictionary<string, JsonElement>
        {
            ["path"] = JsonSerializer.SerializeToElement(customFile),
            ["content"] = JsonSerializer.SerializeToElement("Kiro notes")
        };

        var recovered = await runtime.TryRecoverFolderPermissionAsync(
            "fs.create_file",
            userArgs,
            session,
            sysBlocked,
            "op-user-1",
            CancellationToken.None);

        Assert.True(recovered.Succeeded);
        Assert.True(File.Exists(customFile));
        Assert.Equal("Kiro notes", await File.ReadAllTextAsync(customFile));
        Assert.Contains(requests, r => r.ToolName == "workspace.grant_root" && r.TargetScope == Path.GetFullPath(customFolder));
        Assert.Contains(requests, r => r.ToolName == "fs.create_file");

        var roots = await runtime.Store.GetWorkspaceRootsAsync(null);
        Assert.Contains(roots, r =>
            string.Equals(r.CanonicalPath, Path.GetFullPath(customFolder), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.PermissionProfile, "ReadWrite", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task UiInspectActive_ReturnsElementsAndAddressBarUrl_FromUiInspector()
    {
        var fakeInspector = new FakeUiAutomationInspector(new ActiveWindowUiSnapshot(
            WindowHandle: new nint(4242),
            ProcessId: 1234,
            ProcessName: "msedge",
            WindowTitle: "GitHub - Kiro",
            AddressBarUrl: "https://github.com/example/kiro",
            FocusedElement: new UiElementSnapshot(0, "Edit", "Address and search bar", "addressEdit", "https://github.com/example/kiro", 100, 40, 500, 30, true),
            Elements:
            [
                new UiElementSnapshot(1, "Edit", "Address and search bar", "addressEdit", "https://github.com/example/kiro", 100, 40, 500, 30, true),
                new UiElementSnapshot(2, "Button", "New issue", "newIssueBtn", null, 800, 120, 90, 32, true)
            ],
            CapturedAtUtc: DateTimeOffset.UtcNow));

        var handler = new UiInspectActiveToolHandler(fakeInspector);
        var res = await handler.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "op-ui-1",
            SessionId = "s-ui-1",
            ToolName = "ui.inspect_active",
            Arguments = new Dictionary<string, JsonElement> { ["maxElements"] = JsonSerializer.SerializeToElement(20) }
        }, CancellationToken.None);

        Assert.True(res.Succeeded);
        Assert.Contains("https://github.com/example/kiro", res.OutputJson);
        Assert.Contains("New issue", res.OutputJson);
    }

    [Fact]
    public async Task ScreenContextAdapter_ValidatesScope_AndBilinearPngEncoderWorks()
    {
        var adapter = new ScreenContextAdapter();
        await Assert.ThrowsAsync<ArgumentException>(() => adapter.CaptureAsync("invalid_scope", CancellationToken.None));

        // 4x4 synthetic BGRA buffer (blue on left half, red on right half) -> bilinear downscale to 2x2
        var bgra = new byte[4 * 4 * 4];
        for (var y = 0; y < 4; y++)
        {
            for (var x = 0; x < 4; x++)
            {
                var idx = (y * 4 + x) * 4;
                bgra[idx] = x < 2 ? (byte)255 : (byte)0;     // B
                bgra[idx + 1] = 0;                           // G
                bgra[idx + 2] = x < 2 ? (byte)0 : (byte)255; // R
                bgra[idx + 3] = 255;                         // A
            }
        }

        var (rgb, w, h) = PngEncoder.ConvertBgraToScaledRgb(bgra, 4, 4, maxWidth: 2);
        Assert.Equal(2, w);
        Assert.Equal(2, h);

        var png = PngEncoder.EncodeRgb(rgb, w, h);
        Assert.True(png.Length > 8);
        Assert.Equal(137, png[0]); // PNG signature
        Assert.Equal(80, png[1]);
        Assert.Equal(78, png[2]);
        Assert.Equal(71, png[3]);
    }

    private sealed class FakeUiAutomationInspector(ActiveWindowUiSnapshot? snapshot) : IUiAutomationInspector
    {
        public Task<ActiveWindowUiSnapshot?> InspectActiveWindowAsync(int maxElements = 40, CancellationToken cancellationToken = default) =>
            Task.FromResult(snapshot);
    }

    [Fact]
    public async Task BrowserNavigateToolHandler_PassesHeadlessFlag_AndDefaultsToHeadlessTrue()
    {
        var browser = new FakeBrowserAdapter();
        var handler = new BrowserNavigateToolHandler(browser);

        var defaultRes = await handler.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "nav-default",
            ToolName = "browser.navigate",
            SessionId = "s-nav",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["url"] = JsonSerializer.SerializeToElement("https://example.com/a")
            }
        }, CancellationToken.None);

        var headedRes = await handler.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "nav-headed",
            ToolName = "browser.navigate",
            SessionId = "s-nav",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["url"] = JsonSerializer.SerializeToElement("https://example.com/b"),
                ["headless"] = JsonSerializer.SerializeToElement(false)
            }
        }, CancellationToken.None);

        var explicitHeadlessRes = await handler.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "nav-headless",
            ToolName = "browser.navigate",
            SessionId = "s-nav",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["url"] = JsonSerializer.SerializeToElement("https://example.com/c"),
                ["headless"] = JsonSerializer.SerializeToElement(true)
            }
        }, CancellationToken.None);

        Assert.True(defaultRes.Succeeded);
        Assert.Contains("[headless]", defaultRes.Verification.Summary);
        Assert.True(headedRes.Succeeded);
        Assert.Contains("[headed]", headedRes.Verification.Summary);
        Assert.Contains("\"mode\":\"headed\"", headedRes.OutputJson);
        Assert.True(explicitHeadlessRes.Succeeded);
        Assert.Contains("[headless]", explicitHeadlessRes.Verification.Summary);

        Assert.Equal(
            [
                ("https://example.com/a", true),
                ("https://example.com/b", false),
                ("https://example.com/c", true)
            ],
            browser.Navigations);
    }

    [Fact]
    public async Task PlaywrightBrowserAdapter_ModeSwitch_ResetsSession_AndPreservesFallbackLaunchOptions()
    {
        var headlessChain = PlaywrightBrowserAdapter.BuildLaunchOptionsChain(headless: true);
        var headedChain = PlaywrightBrowserAdapter.BuildLaunchOptionsChain(headless: false);

        Assert.Equal(new string?[] { null, "msedge", "chrome" }, headlessChain.Select(o => o.Channel));
        Assert.All(headlessChain, o => Assert.True(o.Headless));
        Assert.Equal(new string?[] { null, "msedge", "chrome" }, headedChain.Select(o => o.Channel));
        Assert.All(headedChain, o => Assert.False(o.Headless));

        await using var adapter = new PlaywrightBrowserAdapter();
        var resetCalls = 0;

        // First call with no active mode should not trigger a reset.
        Assert.False(await adapter.EnsureModeCompatibilityAsync(true, () => { resetCalls++; return Task.CompletedTask; }));
        Assert.Equal(0, resetCalls);

        // Same mode (true -> true) keeps the session open without resetting.
        adapter.SetCurrentModeForTesting(true);
        Assert.False(await adapter.EnsureModeCompatibilityAsync(true, () => { resetCalls++; return Task.CompletedTask; }));
        Assert.Equal(0, resetCalls);
        Assert.True(adapter.CurrentHeadlessMode);

        // Switching true -> false resets session so it can relaunch headed.
        Assert.True(await adapter.EnsureModeCompatibilityAsync(false, () => { resetCalls++; return Task.CompletedTask; }));
        Assert.Equal(1, resetCalls);
        Assert.Null(adapter.CurrentHeadlessMode);

        // Switching false -> true resets session so it can relaunch headless.
        adapter.SetCurrentModeForTesting(false);
        Assert.True(await adapter.EnsureModeCompatibilityAsync(true, () => { resetCalls++; return Task.CompletedTask; }));
        Assert.Equal(2, resetCalls);
        Assert.Null(adapter.CurrentHeadlessMode);
    }

    [Fact]
    public void BuildBoundedChatHistory_PreservesFullRecentReplies_AndScalesWithContextWindow()
    {
        var longRecentReply = new string('A', 2_500);
        var veryLargeOldTurn = new string('B', 7_500);
        var history = new List<ChatMessage>();

        for (var i = 0; i < 18; i++)
        {
            history.Add(new ChatMessage(i % 2 == 0 ? "user" : "assistant", i < 12 ? veryLargeOldTurn : $"Old msg {i}"));
        }
        history.Add(new ChatMessage("user", "Follow-up question about the plan"));
        history.Add(new ChatMessage("assistant", longRecentReply));

        // Large-context model (1M tokens): preserves all 20 turns and keeps recent 2,500-char reply completely unclipped.
        var largeWindow = AgentRuntime.BuildBoundedChatHistory(history, 1_000_000);
        Assert.Equal(20, largeWindow.Count);
        Assert.Equal(longRecentReply, largeWindow[^1].Content);

        // Small-context model (8,192 tokens -> 16,000-char budget): drops oldest turns to fit budget while preserving latest turn cleanly.
        var smallWindow = AgentRuntime.BuildBoundedChatHistory(history, 8_192);
        Assert.True(smallWindow.Count < 20);
        Assert.True(smallWindow.Count >= 2);
        Assert.Equal(longRecentReply, smallWindow[^1].Content);
        Assert.Equal("Follow-up question about the plan", smallWindow[^2].Content);
    }

    [Fact]
    public void WindowsAudioRecorder_SupportsLongCaptures_AndDiscardIsSafe()
    {
        Assert.True(WindowsAudioRecorder.MaxCaptureSeconds >= 600);
        using var recorder = new WindowsAudioRecorder();
        Assert.False(recorder.IsRecording);
        recorder.DiscardCapture();
        Assert.False(recorder.IsRecording);
    }

    [Fact]
    public async Task ModularMemory_IndexesAllPastChats_SupportsSearchTranscriptAndRemember()
    {
        var dbDir = Path.Combine(_tempDir, "modular-memory");
        var paths = new AppDataPaths(dbDir);
        var runtime = new AgentRuntime(paths);
        await runtime.InitializeAsync();

        var oldSessionId = "11111111222233334444555566667777";
        var baseTime = DateTimeOffset.UtcNow.AddDays(-5);

        await runtime.Store.CreateSessionAsync(new InteractionSession
        {
            Id = oldSessionId,
            StartedAtUtc = baseTime,
            Status = SessionStatus.Closed,
            Mode = InteractionMode.Ask
        });

        await runtime.Store.AppendSessionEventAsync(new SessionEvent
        {
            Id = "evt-old-1",
            SessionId = oldSessionId,
            TimestampUtc = baseTime.AddSeconds(5),
            EventType = "UserInput",
            Source = "User",
            RedactedPayloadJson = JsonSerializer.Serialize(new { text = "Please remember the secret codename zephyr-protocol-42 for the deployment.", mode = "Ask" })
        });
        await runtime.Store.AppendSessionEventAsync(new SessionEvent
        {
            Id = "evt-old-2",
            SessionId = oldSessionId,
            TimestampUtc = baseTime.AddSeconds(12),
            EventType = "AgentReply",
            Source = "Runtime",
            RedactedPayloadJson = JsonSerializer.Serialize(new { text = "Got it, noted zephyr-protocol-42 cleanly." })
        });

        // Add 12 newer non-empty sessions so oldSessionId sits far past the first 5 summaries.
        for (var i = 0; i < 12; i++)
        {
            var sid = $"aaaaaaaabbbbccccddddeeeeffff{i:0000}";
            var ts = DateTimeOffset.UtcNow.AddMinutes(-20 + i);
            await runtime.Store.CreateSessionAsync(new InteractionSession
            {
                Id = sid,
                StartedAtUtc = ts,
                Status = SessionStatus.Closed,
                Mode = InteractionMode.Ask
            });
            await runtime.Store.AppendSessionEventAsync(new SessionEvent
            {
                Id = $"evt-new-{i}",
                SessionId = sid,
                TimestampUtc = ts.AddSeconds(1),
                EventType = "UserInput",
                Source = "User",
                RedactedPayloadJson = JsonSerializer.Serialize(new { text = $"Routine question {i}", mode = "Ask" })
            });
        }

        // 1. Catalog returns non-empty sessions compactly
        var catalog = await runtime.Store.ListSessionCatalogAsync(limit: 15);
        Assert.Equal(13, catalog.Count);

        // 2. FTS5 search finds the session 13 chats back by keyword
        var searchHandler = new MemorySearchHistoryToolHandler(runtime.Store);
        var searchRes = await searchHandler.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "op-search",
            ToolName = "memory.search_history",
            SessionId = "current-session",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["query"] = JsonSerializer.SerializeToElement("zephyr-protocol-42")
            }
        }, CancellationToken.None);
        Assert.True(searchRes.Succeeded);
        Assert.Contains(oldSessionId, searchRes.OutputJson);
        Assert.Contains("zephyr-protocol-42", searchRes.OutputJson);

        // 3. GetSessionTranscript loads full turns even via 8-char short prefix
        var getSessionHandler = new MemoryGetSessionToolHandler(runtime.Store);
        var getRes = await getSessionHandler.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "op-get",
            ToolName = "memory.get_session",
            SessionId = "current-session",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["sessionId"] = JsonSerializer.SerializeToElement(oldSessionId[..8])
            }
        }, CancellationToken.None);
        Assert.True(getRes.Succeeded);
        Assert.Contains("Got it, noted zephyr-protocol-42 cleanly.", getRes.OutputJson);

        // 4. MemoryRememberToolHandler persists Approved durable memory searchable via FTS
        var rememberHandler = new MemoryRememberToolHandler(runtime.Store);
        var remRes = await rememberHandler.ExecuteAsync(new ToolInvocationRequest
        {
            OperationId = "op-rem",
            ToolName = "memory.remember",
            SessionId = "current-session",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["content"] = JsonSerializer.SerializeToElement("User prefers British male assistant voice Archie."),
                ["category"] = JsonSerializer.SerializeToElement("Profile")
            }
        }, CancellationToken.None);
        Assert.True(remRes.Succeeded);

        var durableHits = await runtime.Store.SearchMemoriesAsync("\"Archie\"", scopeId: null, limit: 5);
        Assert.Single(durableHits);
        Assert.Equal(MemoryStatus.Approved, durableHits[0].Status);
    }

    [Fact]
    public void DefaultPolicyEngine_EnforcesAllThreePermissionModes()
    {
        var currentMode = ExecutionPermissionMode.AutoReadAskWrite;
        var engine = new DefaultPolicyEngine(() => currentMode);
        var approvedRoot = new WorkspaceRoot
        {
            Id = "rw-1",
            WorkspaceId = "ws-1",
            CanonicalPath = @"C:\Users\Test\Project",
            PermissionProfile = "ReadWrite",
            RegisteredAtUtc = DateTimeOffset.UtcNow
        };
        var readOnlyRoot = approvedRoot with { Id = "ro-1", CanonicalPath = @"C:\Users\Test\Docs", PermissionProfile = "ReadOnly" };

        var readDef = new ToolDefinition
        {
            Name = "fs.read_file",
            Version = "1.0.0",
            Purpose = "Read file",
            PermissionClass = ToolPermissionClass.ReadOnlyApprovedScope,
            SideEffectClass = ToolSideEffectClass.LocalReadOnly,
            Timeout = TimeSpan.FromSeconds(5),
            SupportsCancellation = true,
            IsIdempotent = true,
            VerificationMethod = "ok",
            Maturity = ToolMaturity.Supported
        };
        var editDef = readDef with
        {
            Name = "fs.edit_file",
            Purpose = "Edit file",
            PermissionClass = ToolPermissionClass.ReversibleLocalMutation,
            SideEffectClass = ToolSideEffectClass.LocalMutation
        };
        var browserClickDef = readDef with
        {
            Name = "browser.click",
            Purpose = "Click element",
            PermissionClass = ToolPermissionClass.ExternallyVisibleOrSensitive,
            SideEffectClass = ToolSideEffectClass.ExternalOrDestructive
        };

        var readReq = new ToolInvocationRequest
        {
            OperationId = "op-r",
            ToolName = "fs.read_file",
            SessionId = "s-1",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["path"] = JsonSerializer.SerializeToElement(@"C:\Users\Test\Project\README.md")
            }
        };
        var editReq = readReq with { OperationId = "op-e", ToolName = "fs.edit_file" };
        var roEditReq = new ToolInvocationRequest
        {
            OperationId = "op-roe",
            ToolName = "fs.edit_file",
            SessionId = "s-1",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["path"] = JsonSerializer.SerializeToElement(@"C:\Users\Test\Docs\notes.txt")
            }
        };
        var clickReq = new ToolInvocationRequest
        {
            OperationId = "op-c",
            ToolName = "browser.click",
            SessionId = "s-1",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["selector"] = JsonSerializer.SerializeToElement("#submit")
            }
        };

        // Mode 1: AskEverything blocks even reads in approved ReadWrite root until explicitly approved.
        currentMode = ExecutionPermissionMode.AskEverything;
        var m1Read = engine.Evaluate(readDef, readReq, [approvedRoot]);
        Assert.False(m1Read.IsAllowed);
        Assert.True(m1Read.RequiresUserApproval);
        Assert.Equal("APPROVAL_REQUIRED", m1Read.DeniedErrorCode);
        Assert.True(engine.Evaluate(readDef, readReq with { ExplicitUserApprovalGranted = true }, [approvedRoot]).IsAllowed);

        // Mode 2: AutoReadAskWrite allows reads automatically, gates writes.
        currentMode = ExecutionPermissionMode.AutoReadAskWrite;
        Assert.True(engine.Evaluate(readDef, readReq, [approvedRoot]).IsAllowed);
        var m2Edit = engine.Evaluate(editDef, editReq, [approvedRoot]);
        Assert.False(m2Edit.IsAllowed);
        Assert.True(m2Edit.RequiresUserApproval);

        // Mode 3: AutonomousApproved allows both reads and edits inside ReadWrite approved root,
        // still blocks mutations in ReadOnly root, and still gates ExternallyVisibleOrSensitive tools.
        currentMode = ExecutionPermissionMode.AutonomousApproved;
        Assert.True(engine.Evaluate(readDef, readReq, [approvedRoot]).IsAllowed);
        Assert.True(engine.Evaluate(editDef, editReq, [approvedRoot]).IsAllowed);
        var m3ReadOnlyEdit = engine.Evaluate(editDef, roEditReq, [readOnlyRoot]);
        Assert.False(m3ReadOnlyEdit.IsAllowed);
        Assert.Equal("READ_ONLY_ROOT", m3ReadOnlyEdit.DeniedErrorCode);
        var m3Click = engine.Evaluate(browserClickDef, clickReq, [approvedRoot]);
        Assert.False(m3Click.IsAllowed);
        Assert.True(m3Click.RequiresUserApproval);
    }

    [Fact]
    public async Task TryRecoverFolderPermissionAsync_RespectsUserChosenScopeProfileFromPopup()
    {
        var runtime = new AgentRuntime(new AppDataPaths(_tempDir));
        await runtime.InitializeAsync();
        var session = await runtime.BeginFreshSessionAsync(InteractionMode.Do);

        var targetFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "KiroScopePopupTest_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(targetFolder);
        try
        {
            var filePath = Path.Combine(targetFolder, "sample.txt");
            await File.WriteAllTextAsync(filePath, "hello scope picker");

            ApprovalRequest? capturedReq = null;
            runtime.ApprovalRequested += (_, req) =>
            {
                capturedReq = req;
                // User picks ReadWrite in the unapproved-folder popup even though it was triggered by a read tool.
                _ = Task.Run(() => runtime.ResolveApprovalAsync(req.ApprovalId, approved: true, allowForSession: false, grantedScopeProfile: "ReadWrite"));
            };

            var blocked = new ToolExecutionResult
            {
                OperationId = "op-scope",
                ToolName = "fs.read_file",
                Succeeded = false,
                ErrorCode = "PATH_DENIED",
                ErrorMessage = "Denied",
                Verification = new VerificationOutcome(false, "Denied")
            };

            var args = new Dictionary<string, JsonElement>
            {
                ["path"] = JsonSerializer.SerializeToElement(filePath)
            };

            var recovered = await runtime.TryRecoverFolderPermissionAsync("fs.read_file", args, session, blocked, "op-scope", CancellationToken.None);
            Assert.True(recovered.Succeeded);
            Assert.NotNull(capturedReq);
            Assert.Equal("ReadOnly", capturedReq!.SuggestedGrantProfile);

            var roots = await runtime.Store.GetWorkspaceRootsAsync();
            var added = roots.FirstOrDefault(r => r.CanonicalPath.Equals(targetFolder, StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(added);
            Assert.Equal("ReadWrite", added!.PermissionProfile);
        }
        finally
        {
            if (Directory.Exists(targetFolder))
            {
                Directory.Delete(targetFolder, recursive: true);
            }
        }
    }

    [Fact]
    public void SpeechFormatting_ReadsLongStoriesInFull_SummarizesLongChecklists_AndChunksCleanly()
    {
        // 1. Long story (> 1,600 chars, no code/tables/long checklist) stays intact in full (not cut at 1,000!)
        var storySentence = "In the quiet coastal town of Oakhaven, a lantern keeper tended the cliffs every evening without fail. ";
        var longStory = string.Concat(Enumerable.Repeat(storySentence, 17)).Trim();
        Assert.True(longStory.Length > 1500);

        var storySpoken = AgentRuntime.BuildConciseSpokenSummary(longStory);
        Assert.Equal(longStory, storySpoken);

        // 2. Long structured technical checklist (>= 5 list items & > 450 chars) gets summarized cleanly for voice
        var longChecklist = string.Join("\n",
        [
            "Here is the 3-mode verification checklist for your runtime engine:",
            "1. Switch to AskEverything in Folders & Access and test a read inside your project directory to confirm an approval prompt appears cleanly.",
            "2. Approve the prompt once and verify file reads complete without writing anything extra to disk.",
            "3. Switch to AutoReadAskWrite and verify file reads succeed immediately while file edits still prompt for approval.",
            "4. Switch to AutonomousApproved and test editing inside a ReadWrite folder without a blocking confirmation modal.",
            "5. Attempt a mutation inside a ReadOnly folder or external sensitive call to confirm safety rails remain strictly enforced."
        ]);

        var checklistSpoken = AgentRuntime.BuildConciseSpokenSummary(longChecklist);
        Assert.True(checklistSpoken.Length < 400);
        Assert.Contains("chat", checklistSpoken, StringComparison.OrdinalIgnoreCase);

        // 3. Long story chunks cleanly at <= 1,200 chars along sentence boundaries without losing words
        var twoChunkStory = string.Concat(Enumerable.Repeat(storySentence, 28)).Trim();
        var chunks = CartesiaTtsProvider.SplitIntoSpeechChunks(twoChunkStory, maxChunkChars: 1200);
        Assert.True(chunks.Count >= 2);
        Assert.All(chunks, c => Assert.True(c.Length <= 1200));
        Assert.Equal(twoChunkStory, string.Join(" ", chunks));
    }

    [Fact]
    public void WindowsAudioRecorder_ComputeRms16Bit_MeasuresSilenceAndSignal()
    {
        var silence = new byte[320];
        Assert.Equal(0f, WindowsAudioRecorder.ComputeRms16Bit(silence));

        var loud = new byte[320];
        for (var i = 0; i < loud.Length; i += 2)
        {
            short sample = 16384; // 0.5 amplitude
            loud[i] = (byte)(sample & 0xFF);
            loud[i + 1] = (byte)((sample >> 8) & 0xFF);
        }

        var rms = WindowsAudioRecorder.ComputeRms16Bit(loud);
        Assert.InRange(rms, 0.49f, 0.51f);
    }

    [Fact]
    public async Task LiveCall_Greeting_ScreenVision_AndEndCall_WorkEndToEnd()
    {
        var dbDir = Path.Combine(_tempDir, "live-call-e2e");
        var capturedBodies = new List<string>();
        using var httpClient = new HttpClient(new StubHttpHandler(async req =>
        {
            var body = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync();
            capturedBodies.Add(body);
            var isVision = body.Contains("image_url", StringComparison.Ordinal);
            var replyText = isVision
                ? "You have Visual Studio Code open with AgentRuntime.cs."
                : "I can see Visual Studio Code open on Display 1.";
            return JsonOk(new
            {
                choices = new[]
                {
                    new { message = new { content = replyText } }
                }
            });
        }));

        var runtime = new AgentRuntime(new AppDataPaths(dbDir), httpClient);
        await runtime.InitializeAsync();
        await runtime.SaveProviderConfigAsync(runtime.CurrentProviderConfig with
        {
            LlmBaseUrl = "http://localhost:9999/v1",
            LlmModelId = "test-llm",
            LlmSupportsVision = true,
            LlmSupportsToolCalls = false
        });

        var spokenLines = new List<string>();
        runtime.TtsProvider = new FakeTtsProvider(spokenLines);
        runtime.SttProvider = new FakeSttProvider("What is on my screen right now?");

        var grabCount = 0;
        runtime.LiveCallFrameGrabber = _ =>
        {
            grabCount++;
            return Task.FromResult<byte[]?>(PngEncoder.EncodeRgb(new byte[2 * 2 * 3], 2, 2));
        };

        await runtime.StartLiveCallAsync("Display 1");
        Assert.True(runtime.IsLiveCallActive);
        Assert.Equal("Display 1", runtime.LiveCallTargetLabel);
        Assert.Single(spokenLines);
        Assert.Contains("Display 1", spokenLines[0]);

        runtime.NotifyLiveCallListeningState(true);
        Assert.Equal(AgentRuntimeState.Listening, runtime.StateMachine.CurrentState);
        runtime.NotifyLiveCallListeningState(false);
        Assert.Equal(AgentRuntimeState.Idle, runtime.StateMachine.CurrentState);

        var wav = WindowsAudioRecorder.WrapPcmAsWav(new byte[1600]);
        var reply = await runtime.SubmitLiveCallVoiceUtteranceAsync(wav);

        Assert.NotNull(reply);
        Assert.Equal(1, grabCount);
        Assert.True(runtime.LiveCallScreenContextUpdatedUtc > DateTimeOffset.MinValue);
        Assert.Contains("Visual Studio Code", reply!.ResponseText);
        Assert.Equal(2, capturedBodies.Count);
        Assert.Contains("image_url", capturedBodies[0]);

        // Second utterance within 2.5s reuses the cached rolling screen view without a blocking frame grab.
        var reply2 = await runtime.SubmitLiveCallVoiceUtteranceAsync(wav);
        Assert.NotNull(reply2);
        Assert.Equal(1, grabCount);

        using var payloadDoc = JsonDocument.Parse(capturedBodies[1]);
        var systemContextMsg = payloadDoc.RootElement
            .GetProperty("messages")
            .EnumerateArray()
            .Select(m => m.GetProperty("content").GetString() ?? string.Empty)
            .FirstOrDefault(c => c.Contains("<workspace_context", StringComparison.Ordinal)) ?? string.Empty;

        Assert.Contains("[LiveCall active=\"true\" watching=\"Display 1\"]", systemContextMsg);
        Assert.Contains("<live_screen_view>", systemContextMsg);
        Assert.Contains("You have Visual Studio Code open with AgentRuntime.cs.", systemContextMsg);

        runtime.UpdateLiveCallTarget("Edge");
        Assert.Equal("Edge", runtime.LiveCallTargetLabel);

        runtime.EndLiveCall();
        Assert.False(runtime.IsLiveCallActive);
        Assert.Null(runtime.LiveCallTargetLabel);
    }

    private sealed class FakeTtsProvider(List<string> spoken) : ITextToSpeechProvider
    {
        public string ProviderId => "fake-tts";
        public bool IsAvailable => true;
        public Task SpeakAsync(string text, CancellationToken cancellationToken)
        {
            spoken.Add(text);
            return Task.CompletedTask;
        }
        public void Stop() { }
    }

    private sealed class FakeSttProvider(string transcript) : ISpeechToTextProvider
    {
        public string ProviderId => "fake-stt";
        public bool IsAvailable => true;
        public Task<string> TranscribeAsync(CancellationToken cancellationToken) => Task.FromResult(transcript);
    }
}
