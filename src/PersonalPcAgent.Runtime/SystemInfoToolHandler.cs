using System.Runtime.InteropServices;
using System.Text.Json;
using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Core.Tools;

namespace PersonalPcAgent.Runtime;

/// <summary>
/// Read-only Phase 1 capability returning non-sensitive local OS/runtime facts through the ExecutionBroker.
/// </summary>
public sealed class SystemInfoToolHandler : IToolHandler
{
    public ToolDefinition Definition { get; } = new()
    {
        Name = "system.get_environment_summary",
        Version = "1.0.0",
        Purpose = "Return non-sensitive OS, process architecture and memory summary for diagnostics.",
        InputParameters = [],
        OutputSchemaDescription = "JSON object with osDescription, architecture, processorCount, workingSetMb.",
        PermissionClass = ToolPermissionClass.ReadOnlyApprovedScope,
        SideEffectClass = ToolSideEffectClass.LocalReadOnly,
        Preconditions = ["Process is running on Windows."],
        Timeout = TimeSpan.FromSeconds(5),
        SupportsCancellation = true,
        IsIdempotent = true,
        VerificationMethod = "Assert returned JSON contains non-empty osDescription and positive processorCount.",
        Maturity = ToolMaturity.Supported
    };

    public Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var workingSetMb = Math.Round(Environment.WorkingSet / (1024.0 * 1024.0), 1);
        var payload = new
        {
            osDescription = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            framework = RuntimeInformation.FrameworkDescription,
            processorCount = Environment.ProcessorCount,
            workingSetMb
        };

        var json = JsonSerializer.Serialize(payload);
        var verified = !string.IsNullOrWhiteSpace(payload.osDescription) && payload.processorCount > 0;

        return Task.FromResult(new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = verified,
            OutputJson = json,
            Verification = new VerificationOutcome(verified, verified
                ? "Verified non-empty OS description and processor count."
                : "Verification failed: missing OS or processor metadata.")
        });
    }
}
