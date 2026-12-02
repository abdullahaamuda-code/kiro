using System.Text.Json;
using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Core.Tools;

namespace PersonalPcAgent.Providers;

public sealed class WebSearchToolHandler : IToolHandler
{
    private readonly IStructuredSearchProvider _searchProvider;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "web.search",
        Version = "1.0.0",
        Purpose = "Search public web results via the configured headless/keyless search provider.",
        InputParameters =
        [
            new ToolParameterSpec("query", "string", true, "Search query text."),
            new ToolParameterSpec("maxResults", "integer", false, "Maximum results (1-10).")
        ],
        OutputSchemaDescription = "JSON array of title, url, snippet, sourceEngine, retrievedAtUtc.",
        PermissionClass = ToolPermissionClass.ReadOnlyApprovedScope,
        SideEffectClass = ToolSideEffectClass.LocalReadOnly,
        Timeout = TimeSpan.FromSeconds(20),
        SupportsCancellation = true,
        IsIdempotent = true,
        VerificationMethod = "Assert JSON array returned without error.",
        Maturity = ToolMaturity.Supported
    };

    public WebSearchToolHandler(IStructuredSearchProvider searchProvider)
    {
        _searchProvider = searchProvider;
    }

    public async Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        var query = request.Arguments["query"].GetString() ?? string.Empty;
        var maxResults = request.Arguments.TryGetValue("maxResults", out var maxEl) && maxEl.TryGetInt32(out var val) ? val : 5;

        var results = await _searchProvider.SearchDetailedAsync(query, maxResults, cancellationToken);
        var json = JsonSerializer.Serialize(results);
        return new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = true,
            OutputJson = json,
            Verification = new VerificationOutcome(true, $"Returned {results.Count} sourced search result(s).")
        };
    }
}

public sealed class WebFetchPageToolHandler : IToolHandler
{
    private readonly HeadlessWebSearchProvider _webProvider;

    public ToolDefinition Definition { get; } = new()
    {
        Name = "web.fetch_page",
        Version = "1.0.0",
        Purpose = "Fetch and extract readable text from an http/https URL inside an untrusted-content boundary.",
        InputParameters =
        [
            new ToolParameterSpec("url", "string", true, "Target http or https URL.")
        ],
        OutputSchemaDescription = "Readable text wrapped in <untrusted_web_content> boundary.",
        PermissionClass = ToolPermissionClass.LowRiskLocalAction,
        SideEffectClass = ToolSideEffectClass.LocalReadOnly,
        Timeout = TimeSpan.FromSeconds(20),
        SupportsCancellation = true,
        IsIdempotent = true,
        VerificationMethod = "Assert non-empty untrusted_web_content block returned.",
        Maturity = ToolMaturity.Supported
    };

    public WebFetchPageToolHandler(HeadlessWebSearchProvider webProvider)
    {
        _webProvider = webProvider;
    }

    public async Task<ToolExecutionResult> ExecuteAsync(ToolInvocationRequest request, CancellationToken cancellationToken)
    {
        var url = request.Arguments["url"].GetString() ?? string.Empty;
        var text = await _webProvider.FetchReadablePageAsync(url, cancellationToken);
        var verified = text.Contains("<untrusted_web_content", StringComparison.Ordinal);
        return new ToolExecutionResult
        {
            OperationId = request.OperationId,
            ToolName = Definition.Name,
            Succeeded = verified,
            OutputJson = JsonSerializer.Serialize(new { url, content = text }),
            Verification = new VerificationOutcome(verified, verified
                ? "Fetched and isolated readable webpage content."
                : "Failed to verify extracted webpage envelope.")
        };
    }
}
