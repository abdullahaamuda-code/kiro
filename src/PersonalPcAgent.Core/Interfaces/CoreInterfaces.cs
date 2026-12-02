using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Core.Tools;

namespace PersonalPcAgent.Core.Interfaces;

public interface IToolHandler
{
    ToolDefinition Definition { get; }
    Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken);
}

public interface IToolRegistry
{
    void Register(IToolHandler handler);
    bool TryGetHandler(string toolName, out IToolHandler? handler);
    IReadOnlyList<ToolDefinition> ListDefinitions();
}

public interface IPolicyEngine
{
    PolicyDecision Evaluate(ToolDefinition definition, ToolInvocationRequest request, IReadOnlyList<WorkspaceRoot> approvedRoots);
}

public interface IExecutionBroker
{
    Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken);
}

public interface IContextResolver
{
    Task<ContextResolutionResult> ResolveAsync(
        string userInput,
        InteractionSession session,
        ForegroundContextSnapshot? foreground,
        CancellationToken cancellationToken);
}

public sealed record ProviderCapabilities(
    bool SupportsStreaming,
    bool SupportsToolCalls,
    bool SupportsStructuredJson,
    bool SupportsVision,
    int MaxContextTokens);

public interface IModelProvider
{
    string ProviderId { get; }
    ProviderCapabilities Capabilities { get; }
    Task<string> CompleteAsync(string prompt, CancellationToken cancellationToken);
}

public interface ISpeechToTextProvider
{
    string ProviderId { get; }
    bool IsAvailable { get; }
    Task<string> TranscribeAsync(CancellationToken cancellationToken);
}

public interface ITextToSpeechProvider
{
    string ProviderId { get; }
    bool IsAvailable { get; }
    Task SpeakAsync(string text, CancellationToken cancellationToken);
}

public interface ISearchProvider
{
    string ProviderId { get; }
    Task<IReadOnlyList<string>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken);
}

public interface ISecretStore
{
    Task SaveSecretAsync(string key, string plaintext, CancellationToken cancellationToken = default);
    Task<string?> ReadSecretAsync(string key, CancellationToken cancellationToken = default);
    Task DeleteSecretAsync(string key, CancellationToken cancellationToken = default);
}

public interface IStructuredLogger
{
    void Info(string category, string message, IReadOnlyDictionary<string, object?>? properties = null);
    void Warn(string category, string message, IReadOnlyDictionary<string, object?>? properties = null);
    void Error(string category, string message, Exception? exception = null, IReadOnlyDictionary<string, object?>? properties = null);
}
