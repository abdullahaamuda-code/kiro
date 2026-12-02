using System.Collections.Concurrent;
using System.Text.Json;
using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Core.Tools;
using PersonalPcAgent.Memory;
using PersonalPcAgent.Security;

namespace PersonalPcAgent.Runtime;

/// <summary>
/// Persisted multi-step task orchestrator supporting pause, resume, cancellation,
/// step-start persistence before side effects, and crash-safe recovery reconciliation (docs/08).
/// </summary>
public sealed class TaskOrchestrator : ITaskOrchestrator
{
    private sealed class RunningTaskHandle
    {
        public CancellationTokenSource Cts { get; }
        public volatile bool PauseRequested;

        public RunningTaskHandle(CancellationToken linkedToken)
        {
            Cts = CancellationTokenSource.CreateLinkedTokenSource(linkedToken);
        }
    }

    private readonly AgentStore _store;
    private readonly IExecutionBroker _broker;
    private readonly IToolRegistry _registry;
    private readonly StructuredFileLogger _logger;
    private readonly Action<TaskProgressUpdate> _emitProgress;
    private readonly ConcurrentDictionary<string, RunningTaskHandle> _running = new(StringComparer.Ordinal);

    public TaskOrchestrator(
        AgentStore store,
        IExecutionBroker broker,
        IToolRegistry registry,
        StructuredFileLogger logger,
        Action<TaskProgressUpdate> emitProgress)
    {
        _store = store;
        _broker = broker;
        _registry = registry;
        _logger = logger;
        _emitProgress = emitProgress;
    }

    public async Task<TaskRecord> StartTaskPlanAsync(
        TaskPlan plan,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentException.ThrowIfNullOrWhiteSpace(plan.TaskId);
        if (plan.Steps.Count == 0)
        {
            throw new ArgumentException("TaskPlan must contain at least one step.", nameof(plan));
        }

        var now = DateTimeOffset.UtcNow;
        var task = new TaskRecord
        {
            Id = plan.TaskId,
            Title = plan.Title,
            OriginalInstruction = plan.OriginalInstruction,
            Status = AgentTaskStatus.Ready,
            PrimaryWorkspaceId = plan.PrimaryWorkspaceId,
            BackgroundCapable = plan.BackgroundCapable,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        await _store.SaveTaskAsync(task, cancellationToken);

        var steps = new List<TaskStep>(plan.Steps.Count);
        for (var i = 0; i < plan.Steps.Count; i++)
        {
            var spec = plan.Steps[i];
            var perm = _registry.TryGetHandler(spec.ToolName, out var handler) && handler is not null
                ? handler.Definition.PermissionClass.ToString()
                : string.Empty;

            var inputPayload = JsonSerializer.Serialize(new
            {
                title = spec.Title,
                continueOnError = spec.ContinueOnError,
                arguments = spec.Arguments
            });

            var step = new TaskStep
            {
                Id = $"{plan.TaskId}_step_{i + 1:D2}",
                TaskId = plan.TaskId,
                StepOrder = i + 1,
                OperationId = Guid.NewGuid().ToString("N"),
                ToolName = spec.ToolName,
                InputJson = SensitiveDataRedactor.Redact(inputPayload),
                Status = TaskStepStatus.Planned,
                RequiredPermission = perm
            };
            await _store.SaveTaskStepAsync(step, cancellationToken);
            steps.Add(step);
        }

        return await ExecuteStepsCoreAsync(task, steps, sessionId, cancellationToken);
    }

    public async Task<TaskRecord?> PauseTaskAsync(string taskId, CancellationToken cancellationToken = default)
    {
        var task = await _store.GetTaskAsync(taskId, cancellationToken);
        if (task is null)
        {
            return null;
        }

        if (_running.TryGetValue(taskId, out var handle))
        {
            handle.PauseRequested = true;
            _logger.Info("Tasks", $"Pause requested for active task '{taskId}'.");
            return task;
        }

        if (task.Status is AgentTaskStatus.Ready or AgentTaskStatus.Running or AgentTaskStatus.AwaitingApproval)
        {
            var paused = task with { Status = AgentTaskStatus.Paused, UpdatedAtUtc = DateTimeOffset.UtcNow };
            await _store.SaveTaskAsync(paused, cancellationToken);
            _emitProgress(new TaskProgressUpdate(
                paused.Id,
                string.Empty,
                0,
                0,
                "Paused",
                $"Paused: {paused.Title}",
                paused.Title));
            return paused;
        }

        return task;
    }

    public async Task<TaskRecord?> ResumeTaskAsync(
        string taskId,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        var task = await _store.GetTaskAsync(taskId, cancellationToken);
        if (task is null)
        {
            return null;
        }

        var steps = (await _store.ListTaskStepsAsync(taskId, cancellationToken)).ToList();

        // Crash-safety gate: never replay a step that was mid-execution/verifying without a persisted result.
        var interrupted = steps.Where(s => s.Status is TaskStepStatus.Executing or TaskStepStatus.Verifying).ToList();
        if (interrupted.Count > 0 || task.Status is AgentTaskStatus.UnknownOutcome or AgentTaskStatus.RecoveryRequired)
        {
            foreach (var step in interrupted)
            {
                var marked = step with
                {
                    Status = TaskStepStatus.UnknownOutcome,
                    VerificationResult = "Process stopped before step outcome was persisted; review target state before retrying.",
                    CompletedAtUtc = DateTimeOffset.UtcNow
                };
                await _store.SaveTaskStepAsync(marked, cancellationToken);
            }

            var uncertainTask = task with
            {
                Status = AgentTaskStatus.UnknownOutcome,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                OutcomeSummary = "Task stopped mid-step before outcome persistence; manual review required before retry."
            };
            await _store.SaveTaskAsync(uncertainTask, cancellationToken);
            _emitProgress(new TaskProgressUpdate(
                uncertainTask.Id,
                interrupted.FirstOrDefault()?.OperationId ?? string.Empty,
                interrupted.FirstOrDefault()?.StepOrder ?? 0,
                steps.Count,
                "UnknownOutcome",
                "Recovery review required",
                uncertainTask.OutcomeSummary,
                IsCompleted: true,
                IsError: true));
            return uncertainTask;
        }

        if (task.Status == AgentTaskStatus.Completed || task.Status == AgentTaskStatus.Cancelled)
        {
            return task;
        }

        return await ExecuteStepsCoreAsync(task, steps, sessionId, cancellationToken);
    }

    public async Task<TaskRecord?> CancelTaskAsync(string taskId, CancellationToken cancellationToken = default)
    {
        var task = await _store.GetTaskAsync(taskId, cancellationToken);
        if (task is null)
        {
            return null;
        }

        if (_running.TryGetValue(taskId, out var handle))
        {
            handle.Cts.Cancel();
        }

        var steps = await _store.ListTaskStepsAsync(taskId, cancellationToken);
        var completedCount = steps.Count(s => s.Status == TaskStepStatus.Completed);
        foreach (var planned in steps.Where(s => s.Status == TaskStepStatus.Planned))
        {
            await _store.SaveTaskStepAsync(planned with
            {
                Status = TaskStepStatus.Cancelled,
                VerificationResult = "Cancelled prior to execution.",
                CompletedAtUtc = DateTimeOffset.UtcNow
            }, cancellationToken);
        }

        var cancelled = task with
        {
            Status = AgentTaskStatus.Cancelled,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            OutcomeSummary = $"Cancelled ({completedCount}/{steps.Count} step(s) completed prior to stop)."
        };
        await _store.SaveTaskAsync(cancelled, cancellationToken);

        _emitProgress(new TaskProgressUpdate(
            cancelled.Id,
            string.Empty,
            completedCount,
            steps.Count,
            "Cancelled",
            $"Cancelled ({completedCount}/{steps.Count} completed)",
            cancelled.OutcomeSummary,
            IsCompleted: true,
            IsError: false));
        return cancelled;
    }

    public async Task<IReadOnlyList<TaskRecord>> ReconcileInterruptedTasksOnStartupAsync(CancellationToken cancellationToken = default)
    {
        var candidates = await _store.ListRecoverableTasksAsync(cancellationToken);
        var reconciled = new List<TaskRecord>();

        foreach (var task in candidates)
        {
            if (task.Status is AgentTaskStatus.Paused or AgentTaskStatus.RecoveryRequired or AgentTaskStatus.UnknownOutcome)
            {
                continue;
            }

            var steps = await _store.ListTaskStepsAsync(task.Id, cancellationToken);
            var hadInFlightStep = false;

            foreach (var step in steps)
            {
                if (step.Status is TaskStepStatus.Executing or TaskStepStatus.Verifying)
                {
                    hadInFlightStep = true;
                    await _store.SaveTaskStepAsync(step with
                    {
                        Status = TaskStepStatus.UnknownOutcome,
                        VerificationResult = "Interrupted by unexpected shutdown before result persistence; do not blindly replay.",
                        CompletedAtUtc = DateTimeOffset.UtcNow
                    }, cancellationToken);
                }
            }

            var targetStatus = hadInFlightStep ? AgentTaskStatus.UnknownOutcome : AgentTaskStatus.RecoveryRequired;
            var updated = task with
            {
                Status = targetStatus,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                OutcomeSummary = hadInFlightStep
                    ? "Interrupted mid-step on previous run; uncertain step marked UnknownOutcome."
                    : "Interrupted between steps on previous run; ready for user review."
            };
            await _store.SaveTaskAsync(updated, cancellationToken);
            await _store.RecordActivityAsync(new ActivityEvent
            {
                Id = Guid.NewGuid().ToString("N"),
                TaskId = updated.Id,
                TimestampUtc = DateTimeOffset.UtcNow,
                EventType = "TaskCrashRecoveryDetected",
                Severity = "Warn",
                RedactedPayloadJson = JsonSerializer.Serialize(new { updated.Id, status = targetStatus.ToString(), hadInFlightStep })
            }, cancellationToken);

            reconciled.Add(updated);
        }

        return reconciled;
    }

    private async Task<TaskRecord> ExecuteStepsCoreAsync(
        TaskRecord task,
        List<TaskStep> steps,
        string sessionId,
        CancellationToken cancellationToken)
    {
        var handle = new RunningTaskHandle(cancellationToken);
        _running[task.Id] = handle;

        try
        {
            var runningTask = task with { Status = AgentTaskStatus.Running, UpdatedAtUtc = DateTimeOffset.UtcNow };
            await _store.SaveTaskAsync(runningTask, cancellationToken);

            var anyFailed = steps.Any(s => s.Status == TaskStepStatus.Failed);
            var anyCompleted = steps.Any(s => s.Status == TaskStepStatus.Completed);

            for (var i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                if (step.Status != TaskStepStatus.Planned)
                {
                    continue;
                }

                if (handle.PauseRequested)
                {
                    var paused = runningTask with
                    {
                        Status = AgentTaskStatus.Paused,
                        UpdatedAtUtc = DateTimeOffset.UtcNow,
                        CheckpointJson = JsonSerializer.Serialize(new { pausedAtStepOrder = step.StepOrder })
                    };
                    await _store.SaveTaskAsync(paused, cancellationToken);
                    _emitProgress(new TaskProgressUpdate(
                        paused.Id,
                        step.OperationId,
                        step.StepOrder,
                        steps.Count,
                        "Paused",
                        $"Paused before step {step.StepOrder}/{steps.Count}",
                        step.ToolName));
                    return paused;
                }

                if (handle.Cts.IsCancellationRequested)
                {
                    return await FinalizeCancelledAsync(runningTask, steps, anyCompleted, cancellationToken);
                }

                var (stepTitle, continueOnError, args) = ParseStepInput(step);

                // Persist Executing status BEFORE executing the side effect (crash-recovery invariant).
                var executingStep = step with
                {
                    Status = TaskStepStatus.Executing,
                    StartedAtUtc = DateTimeOffset.UtcNow
                };
                await _store.SaveTaskStepAsync(executingStep, handle.Cts.Token);
                steps[i] = executingStep;

                _emitProgress(new TaskProgressUpdate(
                    runningTask.Id,
                    step.OperationId,
                    step.StepOrder,
                    steps.Count,
                    "Executing",
                    stepTitle,
                    step.ToolName,
                    IsCompleted: false,
                    IsError: false));

                var req = new ToolInvocationRequest
                {
                    OperationId = step.OperationId,
                    ToolName = step.ToolName,
                    SessionId = sessionId,
                    TaskId = runningTask.Id,
                    WorkspaceId = runningTask.PrimaryWorkspaceId,
                    Arguments = args
                };

                ToolExecutionResult result;
                try
                {
                    result = await _broker.ExecuteAsync(req, handle.Cts.Token);
                }
                catch (OperationCanceledException)
                {
                    await _store.SaveTaskStepAsync(executingStep with
                    {
                        Status = TaskStepStatus.Cancelled,
                        VerificationResult = "Cancelled during execution.",
                        CompletedAtUtc = DateTimeOffset.UtcNow
                    }, CancellationToken.None);
                    return await FinalizeCancelledAsync(runningTask, steps, anyCompleted, CancellationToken.None);
                }

                if (result.ErrorCode is "CANCELLED" or "APPROVAL_CANCELLED")
                {
                    await _store.SaveTaskStepAsync(executingStep with
                    {
                        Status = TaskStepStatus.Cancelled,
                        VerificationResult = result.Verification.Summary,
                        CompletedAtUtc = DateTimeOffset.UtcNow
                    }, CancellationToken.None);
                    return await FinalizeCancelledAsync(runningTask, steps, anyCompleted, CancellationToken.None);
                }

                if (result.Succeeded)
                {
                    anyCompleted = true;
                    var completedStep = executingStep with
                    {
                        Status = TaskStepStatus.Completed,
                        ApprovalState = result.ErrorCode is null ? "Permitted" : result.ErrorCode,
                        ResultJson = SensitiveDataRedactor.Redact(result.OutputJson),
                        VerificationResult = result.Verification.Summary,
                        CompletedAtUtc = DateTimeOffset.UtcNow
                    };
                    await _store.SaveTaskStepAsync(completedStep, cancellationToken);
                    steps[i] = completedStep;

                    runningTask = runningTask with
                    {
                        UpdatedAtUtc = DateTimeOffset.UtcNow,
                        CheckpointJson = JsonSerializer.Serialize(new { lastCompletedStepOrder = step.StepOrder })
                    };
                    await _store.SaveTaskAsync(runningTask, cancellationToken);

                    _emitProgress(new TaskProgressUpdate(
                        runningTask.Id,
                        step.OperationId,
                        step.StepOrder,
                        steps.Count,
                        "Verifying",
                        stepTitle,
                        result.Verification.Summary,
                        IsCompleted: step.StepOrder == steps.Count && !anyFailed,
                        IsError: false));
                }
                else
                {
                    anyFailed = true;
                    var failedStep = executingStep with
                    {
                        Status = TaskStepStatus.Failed,
                        ResultJson = SensitiveDataRedactor.Redact(JsonSerializer.Serialize(new { result.ErrorCode, result.ErrorMessage })),
                        VerificationResult = result.Verification.Summary,
                        CompletedAtUtc = DateTimeOffset.UtcNow
                    };
                    await _store.SaveTaskStepAsync(failedStep, cancellationToken);
                    steps[i] = failedStep;

                    _emitProgress(new TaskProgressUpdate(
                        runningTask.Id,
                        step.OperationId,
                        step.StepOrder,
                        steps.Count,
                        "Failed",
                        stepTitle,
                        result.ErrorMessage ?? result.Verification.Summary,
                        IsCompleted: !continueOnError || step.StepOrder == steps.Count,
                        IsError: true));

                    if (!continueOnError)
                    {
                        var finalFailStatus = anyCompleted ? AgentTaskStatus.PartiallyCompleted : AgentTaskStatus.Failed;
                        var failedTask = runningTask with
                        {
                            Status = finalFailStatus,
                            UpdatedAtUtc = DateTimeOffset.UtcNow,
                            OutcomeSummary = $"Step {step.StepOrder} ({step.ToolName}) failed: {result.ErrorMessage}"
                        };
                        await _store.SaveTaskAsync(failedTask, cancellationToken);
                        return failedTask;
                    }
                }
            }

            var finalStatus = anyFailed
                ? (anyCompleted ? AgentTaskStatus.PartiallyCompleted : AgentTaskStatus.Failed)
                : AgentTaskStatus.Completed;
            var completedCount = steps.Count(s => s.Status == TaskStepStatus.Completed);
            var finalTask = runningTask with
            {
                Status = finalStatus,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                OutcomeSummary = $"{finalStatus}: {completedCount}/{steps.Count} step(s) completed."
            };
            await _store.SaveTaskAsync(finalTask, cancellationToken);

            _emitProgress(new TaskProgressUpdate(
                finalTask.Id,
                string.Empty,
                steps.Count,
                steps.Count,
                finalStatus.ToString(),
                finalTask.Title,
                finalTask.OutcomeSummary,
                IsCompleted: true,
                IsError: anyFailed));

            return finalTask;
        }
        finally
        {
            _running.TryRemove(task.Id, out _);
            handle.Cts.Dispose();
        }
    }

    private async Task<TaskRecord> FinalizeCancelledAsync(
        TaskRecord task,
        List<TaskStep> steps,
        bool anyCompleted,
        CancellationToken ct)
    {
        foreach (var planned in steps.Where(s => s.Status == TaskStepStatus.Planned))
        {
            await _store.SaveTaskStepAsync(planned with
            {
                Status = TaskStepStatus.Cancelled,
                VerificationResult = "Cancelled prior to execution.",
                CompletedAtUtc = DateTimeOffset.UtcNow
            }, ct);
        }

        var completedCount = steps.Count(s => s.Status == TaskStepStatus.Completed);
        var cancelledTask = task with
        {
            Status = AgentTaskStatus.Cancelled,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            OutcomeSummary = $"Cancelled ({completedCount}/{steps.Count} step(s) completed; {(anyCompleted ? "prior side effects preserved" : "no steps completed")})."
        };
        await _store.SaveTaskAsync(cancelledTask, ct);

        _emitProgress(new TaskProgressUpdate(
            cancelledTask.Id,
            string.Empty,
            completedCount,
            steps.Count,
            "Cancelled",
            $"Cancelled ({completedCount}/{steps.Count})",
            cancelledTask.OutcomeSummary,
            IsCompleted: true,
            IsError: false));

        return cancelledTask;
    }

    private static (string Title, bool ContinueOnError, IReadOnlyDictionary<string, JsonElement> Arguments) ParseStepInput(TaskStep step)
    {
        try
        {
            using var doc = JsonDocument.Parse(step.InputJson);
            var root = doc.RootElement;
            var title = root.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String
                ? tEl.GetString() ?? step.ToolName
                : step.ToolName;
            var continueOnError = root.TryGetProperty("continueOnError", out var cEl) && cEl.ValueKind == JsonValueKind.True;
            var args = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (root.TryGetProperty("arguments", out var aEl) && aEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in aEl.EnumerateObject())
                {
                    args[prop.Name] = prop.Value.Clone();
                }
            }
            return (title, continueOnError, args);
        }
        catch
        {
            return (step.ToolName, false, new Dictionary<string, JsonElement>());
        }
    }
}
