using System.Text.Json;
using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Core.Tools;

namespace PersonalPcAgent.Execution;

/// <summary>
/// Validates tool arguments, enforces policy immediately before execution,
/// blocks asynchronously on user approval when required, applies timeouts, and records audit logs.
/// </summary>
public sealed class ExecutionBroker : IExecutionBroker
{
    private static readonly TimeSpan DefaultApprovalTimeout = TimeSpan.FromMinutes(2);

    private readonly IToolRegistry _registry;
    private readonly IPolicyEngine _policyEngine;
    private readonly Func<string?, CancellationToken, Task<IReadOnlyList<WorkspaceRoot>>> _approvedRootsProvider;
    private readonly IStructuredLogger _logger;
    private readonly IApprovalGate? _approvalGate;
    private readonly TimeSpan _approvalTimeout;

    public ExecutionBroker(
        IToolRegistry registry,
        IPolicyEngine policyEngine,
        Func<string?, CancellationToken, Task<IReadOnlyList<WorkspaceRoot>>> approvedRootsProvider,
        IStructuredLogger logger)
        : this(registry, policyEngine, approvedRootsProvider, logger, approvalGate: null, approvalTimeout: null)
    {
    }

    public ExecutionBroker(
        IToolRegistry registry,
        IPolicyEngine policyEngine,
        Func<string?, CancellationToken, Task<IReadOnlyList<WorkspaceRoot>>> approvedRootsProvider,
        IStructuredLogger logger,
        IApprovalGate? approvalGate,
        TimeSpan? approvalTimeout = null)
    {
        _registry = registry;
        _policyEngine = policyEngine;
        _approvedRootsProvider = approvedRootsProvider;
        _logger = logger;
        _approvalGate = approvalGate;
        _approvalTimeout = approvalTimeout ?? DefaultApprovalTimeout;
    }

    public async Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!_registry.TryGetHandler(request.ToolName, out var handler) || handler is null)
        {
            _logger.Warn("Broker", $"Rejected unknown tool '{request.ToolName}'.");
            return Fail(request, "TOOL_NOT_FOUND", $"Tool '{request.ToolName}' is not registered.");
        }

        var definition = handler.Definition;
        if (!ValidateArguments(definition, request.Arguments, out var validationError))
        {
            _logger.Warn("Broker", $"Schema validation failed for '{definition.Name}': {validationError}");
            return Fail(request, "INVALID_ARGUMENTS", validationError);
        }

        var approvedRoots = await _approvedRootsProvider(request.WorkspaceId, cancellationToken);
        var decision = _policyEngine.Evaluate(definition, request, approvedRoots);
        var effectiveRequest = request;

        if (!decision.IsAllowed)
        {
            if (decision.RequiresUserApproval && _approvalGate is not null)
            {
                var approvalReq = BuildApprovalRequest(definition, request, decision.Reason);
                _logger.Info("Policy", $"Requesting user approval '{approvalReq.ApprovalId}' for '{definition.Name}' (scope={approvalReq.TargetScope}).");

                using var approvalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                approvalCts.CancelAfter(_approvalTimeout);

                ApprovalDecision approvalDecision;
                try
                {
                    approvalDecision = await _approvalGate.RequestApprovalAsync(approvalReq, approvalCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    _logger.Warn("Policy", $"Approval '{approvalReq.ApprovalId}' for '{definition.Name}' timed out.");
                    return Fail(request, "APPROVAL_TIMEOUT", $"Approval request timed out after {_approvalTimeout.TotalSeconds:0.#} seconds.");
                }
                catch (OperationCanceledException)
                {
                    _logger.Info("Policy", $"Approval '{approvalReq.ApprovalId}' for '{definition.Name}' cancelled.");
                    return Fail(request, "APPROVAL_CANCELLED", "Approval request was cancelled.");
                }

                if (!approvalDecision.Approved)
                {
                    _logger.Info("Policy", $"User denied approval '{approvalReq.ApprovalId}' for '{definition.Name}'.");
                    return Fail(request, "APPROVAL_DENIED", $"User denied approval for '{definition.Name}'.");
                }

                // Re-evaluate policy immediately before execution with explicit approval marked.
                effectiveRequest = request with { ExplicitUserApprovalGranted = true };
                approvedRoots = await _approvedRootsProvider(request.WorkspaceId, cancellationToken);
                var recheck = _policyEngine.Evaluate(definition, effectiveRequest, approvedRoots);
                if (!recheck.IsAllowed)
                {
                    var recheckCode = recheck.DeniedErrorCode ?? "POLICY_DENIED";
                    _logger.Warn("Policy", $"Post-approval policy check denied '{definition.Name}' ({recheckCode}): {recheck.Reason}");
                    return Fail(request, recheckCode, recheck.Reason);
                }
            }
            else
            {
                var code = decision.DeniedErrorCode ?? (decision.RequiresUserApproval ? "APPROVAL_REQUIRED" : "POLICY_DENIED");
                _logger.Info("Policy", $"Blocked '{definition.Name}' ({code}): {decision.Reason}");
                return Fail(request, code, decision.Reason);
            }
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(definition.Timeout);

        try
        {
            _logger.Info("Broker", $"Executing '{definition.Name}' (op={effectiveRequest.OperationId}).");
            var result = await handler.ExecuteAsync(effectiveRequest, timeoutCts.Token);
            _logger.Info("Broker", $"Completed '{definition.Name}' succeeded={result.Succeeded} verified={result.Verification.Verified}.");
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.Warn("Broker", $"Tool '{definition.Name}' timed out after {definition.Timeout.TotalSeconds:0.#}s.");
            return Fail(effectiveRequest, "TIMEOUT", $"Operation timed out after {definition.Timeout.TotalSeconds:0.#} seconds.");
        }
        catch (OperationCanceledException)
        {
            _logger.Info("Broker", $"Tool '{definition.Name}' cancelled by user/runtime.");
            return Fail(effectiveRequest, "CANCELLED", "Operation was cancelled.");
        }
        catch (Exception ex)
        {
            _logger.Error("Broker", $"Unhandled exception in tool '{definition.Name}'.", ex);
            return Fail(effectiveRequest, "EXECUTION_ERROR", ex.Message);
        }
    }

    private static ApprovalRequest BuildApprovalRequest(
        ToolDefinition definition,
        ToolInvocationRequest request,
        string reason)
    {
        var targetScope = ExtractTargetScope(request);
        var title = definition.Name switch
        {
            "fs.create_file" => $"Create file {ShortTarget(targetScope)}?",
            "fs.edit_file" => $"Edit file {ShortTarget(targetScope)}?",
            "browser.click" => $"Click page element ({ShortTarget(targetScope)})?",
            "browser.fill" => $"Fill page field ({ShortTarget(targetScope)})?",
            "process.run" => $"Run command in {ShortTarget(targetScope)}?",
            _ => $"Allow {definition.Name} on {ShortTarget(targetScope)}?"
        };

        var canApproveForSession = definition.PermissionClass == ToolPermissionClass.ReversibleLocalMutation;

        return new ApprovalRequest(
            ApprovalId: Guid.NewGuid().ToString("N"),
            ToolName: definition.Name,
            Title: title,
            TargetScope: targetScope,
            RiskLevel: definition.PermissionClass,
            CanApproveForSession: canApproveForSession,
            Reason: reason,
            SessionId: request.SessionId,
            TaskId: request.TaskId,
            OperationId: request.OperationId);
    }

    public static string ExtractTargetScope(ToolInvocationRequest request)
    {
        string[] candidateKeys = ["path", "workingDirectory", "directory", "url", "selector", "app", "command"];
        foreach (var key in candidateKeys)
        {
            if (request.Arguments.TryGetValue(key, out var val) && val.ValueKind == JsonValueKind.String)
            {
                var str = val.GetString();
                if (!string.IsNullOrWhiteSpace(str))
                {
                    if (key == "command" && request.Arguments.TryGetValue("workingDirectory", out var wd) && wd.ValueKind == JsonValueKind.String)
                    {
                        return $"{str} @ {wd.GetString()}";
                    }
                    return str;
                }
            }
        }

        return request.WorkspaceId ?? "local";
    }

    private static string ShortTarget(string scope) =>
        scope.Length > 64 ? "..." + scope[^61..] : scope;

    private static bool ValidateArguments(
        ToolDefinition definition,
        IReadOnlyDictionary<string, JsonElement> arguments,
        out string error)
    {
        foreach (var param in definition.InputParameters)
        {
            var hasArg = arguments.TryGetValue(param.Name, out var value) && value.ValueKind != JsonValueKind.Null && value.ValueKind != JsonValueKind.Undefined;
            if (param.Required && !hasArg)
            {
                error = $"Missing required parameter '{param.Name}'.";
                return false;
            }

            if (hasArg && !MatchesType(value, param.Type))
            {
                error = $"Parameter '{param.Name}' expected type '{param.Type}', got '{value.ValueKind}'.";
                return false;
            }
        }

        error = string.Empty;
        return true;
    }

    private static bool MatchesType(JsonElement element, string expectedType) =>
        expectedType.ToLowerInvariant() switch
        {
            "string" => element.ValueKind == JsonValueKind.String,
            "boolean" or "bool" => element.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "number" or "integer" or "int" => element.ValueKind == JsonValueKind.Number,
            "object" => element.ValueKind == JsonValueKind.Object,
            "array" => element.ValueKind == JsonValueKind.Array,
            _ => true
        };

    private static ToolExecutionResult Fail(ToolInvocationRequest request, string errorCode, string message) =>
        new()
        {
            OperationId = request.OperationId,
            ToolName = request.ToolName,
            Succeeded = false,
            ErrorCode = errorCode,
            ErrorMessage = message,
            Verification = new VerificationOutcome(false, message)
        };
}
