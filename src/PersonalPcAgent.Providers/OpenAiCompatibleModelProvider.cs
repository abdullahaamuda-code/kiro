using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using PersonalPcAgent.Core.Interfaces;

namespace PersonalPcAgent.Providers;

public sealed record ChatMessage(string Role, string Content, byte[]? ImagePng = null);

public sealed record OpenAiToolSpec(string Name, string Description, object ParametersSchema);

/// <summary>
/// Replaceable OpenAI-compatible chat completion provider supporting arbitrary BaseUrl, ModelId and active key pool.
/// </summary>
public sealed class OpenAiCompatibleModelProvider : IModelProvider
{
    private readonly HttpClient _http;
    private readonly Func<ApiKeyPool?> _keyPoolAccessor;
    private Func<ProviderConfig> _configAccessor;

    public string ProviderId => "openai-compatible";

    public ProviderCapabilities Capabilities
    {
        get
        {
            var cfg = _configAccessor();
            return new ProviderCapabilities(
                SupportsStreaming: false,
                SupportsToolCalls: cfg.LlmSupportsToolCalls,
                SupportsStructuredJson: true,
                SupportsVision: cfg.LlmSupportsVision,
                MaxContextTokens: cfg.LlmMaxContextTokens > 0 ? cfg.LlmMaxContextTokens : 128_000);
        }
    }

    public OpenAiCompatibleModelProvider(
        HttpClient httpClient,
        Func<ProviderConfig> configAccessor,
        ApiKeyPool? keyPool = null)
        : this(httpClient, configAccessor, () => keyPool)
    {
    }

    public OpenAiCompatibleModelProvider(
        HttpClient httpClient,
        Func<ProviderConfig> configAccessor,
        Func<ApiKeyPool?> keyPoolAccessor)
    {
        _http = httpClient;
        _configAccessor = configAccessor;
        _keyPoolAccessor = keyPoolAccessor;
    }

    public void UpdateConfigAccessor(Func<ProviderConfig> accessor) => _configAccessor = accessor;

    public async Task<string> CompleteAsync(string prompt, CancellationToken cancellationToken) =>
        await CompleteMessagesAsync([new ChatMessage("user", prompt)], cancellationToken);

    public async Task<string> CompleteMessagesAsync(
        IReadOnlyList<ChatMessage> messages,
        CancellationToken cancellationToken)
    {
        var cfg = _configAccessor();
        if (string.IsNullOrWhiteSpace(cfg.LlmBaseUrl) || string.IsNullOrWhiteSpace(cfg.LlmModelId))
        {
            throw new InvalidOperationException("OpenAI-compatible LLM BaseUrl and ModelId are not configured.");
        }

        var endpoint = BuildChatCompletionsUrl(cfg.LlmBaseUrl);
        var keyPool = _keyPoolAccessor();
        var hasKeys = keyPool is not null && (await keyPool.LoadKeysAsync(cancellationToken)).Count > 0;

        if (hasKeys && keyPool is not null)
        {
            return await keyPool.ExecuteWithFailoverAsync(
                (apiKey, ct) => SendCompletionAsync(endpoint, cfg.LlmModelId, apiKey, messages, ct),
                cancellationToken);
        }

        return await SendCompletionAsync(endpoint, cfg.LlmModelId, apiKey: null, messages, cancellationToken);
    }

    public async Task<string> CompleteVisionAsync(
        string baseUrl,
        string modelId,
        IReadOnlyList<ChatMessage> messages,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        var endpoint = BuildChatCompletionsUrl(baseUrl);
        var cfg = _configAccessor();
        var usePool = string.Equals(baseUrl.TrimEnd('/'), cfg.LlmBaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        var keyPool = usePool ? _keyPoolAccessor() : null;
        var hasKeys = keyPool is not null && (await keyPool.LoadKeysAsync(cancellationToken)).Count > 0;

        if (hasKeys && keyPool is not null)
        {
            return await keyPool.ExecuteWithFailoverAsync(
                (apiKey, ct) => SendCompletionAsync(endpoint, modelId, apiKey, messages, ct, supportsVisionOverride: true),
                cancellationToken);
        }

        return await SendCompletionAsync(endpoint, modelId, apiKey: null, messages, cancellationToken, supportsVisionOverride: true);
    }

    public async Task<string> CompleteMessagesWithToolsAsync(
        IReadOnlyList<ChatMessage> initialMessages,
        IReadOnlyList<OpenAiToolSpec> tools,
        Func<string, JsonElement, CancellationToken, Task<string>> executeTool,
        CancellationToken cancellationToken)
    {
        var cfg = _configAccessor();
        if (string.IsNullOrWhiteSpace(cfg.LlmBaseUrl) || string.IsNullOrWhiteSpace(cfg.LlmModelId))
        {
            throw new InvalidOperationException("OpenAI-compatible LLM BaseUrl and ModelId are not configured.");
        }

        if (tools.Count == 0 || !cfg.LlmSupportsToolCalls)
        {
            return await CompleteMessagesAsync(initialMessages, cancellationToken);
        }

        var endpoint = BuildChatCompletionsUrl(cfg.LlmBaseUrl);
        var keyPool = _keyPoolAccessor();
        var hasKeys = keyPool is not null && (await keyPool.LoadKeysAsync(cancellationToken)).Count > 0;

        async Task<(bool HasResponse, HttpResponseMessage? Response, string Body)> SendStepHttpAsync(object payload, string? apiKey, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }

            var response = await _http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            return (true, response, body);
        }

        async Task<string> SendRequestWithFailoverAsync(object payload, bool allowPlainFallbackOnBadRequest, CancellationToken ct)
        {
            async Task<string> DispatchAsync(string? apiKey, CancellationToken innerCt)
            {
                var (_, response, body) = await SendStepHttpAsync(payload, apiKey, innerCt);
                using (response)
                {
                    if (response is null || !response.IsSuccessStatusCode)
                    {
                        var status = response?.StatusCode ?? System.Net.HttpStatusCode.InternalServerError;
                        if (allowPlainFallbackOnBadRequest && status is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.UnprocessableEntity)
                        {
                            return "__FALLBACK_PLAIN__";
                        }

                        throw new ProviderHttpException(status, FormatHttpError(status, response?.ReasonPhrase, body));
                    }

                    return body;
                }
            }

            if (hasKeys && keyPool is not null)
            {
                return await keyPool.ExecuteWithFailoverAsync(DispatchAsync, ct);
            }

            return await DispatchAsync(null, ct);
        }

        var conversation = initialMessages
            .Select(m => FormatMessagePayload(m, cfg.LlmSupportsVision))
            .ToList<object>();

        var toolPayload = tools.Select(t => new
        {
            type = "function",
            function = new
            {
                name = t.Name,
                description = t.Description,
                parameters = t.ParametersSchema
            }
        }).ToArray();

        for (var step = 0; step < 16; step++)
        {
            var payload = new
            {
                model = cfg.LlmModelId,
                messages = conversation,
                tools = toolPayload,
                tool_choice = "auto",
                temperature = 0.2
            };

            var body = await SendRequestWithFailoverAsync(payload, allowPlainFallbackOnBadRequest: step == 0, cancellationToken);
            if (body == "__FALLBACK_PLAIN__")
            {
                return await CompleteMessagesAsync(initialMessages, cancellationToken);
            }

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            {
                break;
            }

            var msg = choices[0].GetProperty("message");
            if (msg.TryGetProperty("tool_calls", out var toolCalls) &&
                toolCalls.ValueKind == JsonValueKind.Array &&
                toolCalls.GetArrayLength() > 0)
            {
                var assistantRaw = JsonSerializer.Deserialize<JsonElement>(msg.GetRawText());
                conversation.Add(assistantRaw);

                foreach (var tc in toolCalls.EnumerateArray())
                {
                    var callId = tc.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
                    var fnEl = tc.GetProperty("function");
                    var fnName = fnEl.GetProperty("name").GetString() ?? string.Empty;
                    var argsJson = fnEl.TryGetProperty("arguments", out var argsEl) ? argsEl.GetString() ?? "{}" : "{}";

                    string toolOutput;
                    try
                    {
                        using var parsedArgs = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson);
                        toolOutput = await executeTool(fnName, parsedArgs.RootElement.Clone(), cancellationToken);
                    }
                    catch (JsonException)
                    {
                        toolOutput = JsonSerializer.Serialize(new
                        {
                            succeeded = false,
                            errorCode = "MALFORMED_TOOL_ARGUMENTS",
                            error = "Tool arguments were not valid JSON; tool was not executed."
                        });
                    }

                    conversation.Add(new
                    {
                        role = "tool",
                        tool_call_id = callId,
                        content = toolOutput
                    });
                }

                continue;
            }

            if (msg.TryGetProperty("content", out var content))
            {
                return content.GetString() ?? string.Empty;
            }
        }

        // Loop exhausted (8 tool steps): synthesize final answer from accumulated tool results without tools.
        conversation.Add(new
        {
            role = "user",
            content = "You have reached the tool-step limit for this turn. Summarize what you found or completed based on the tool outputs above."
        });

        var finalPayload = new
        {
            model = cfg.LlmModelId,
            messages = conversation,
            temperature = 0.2
        };

        var finalBody = await SendRequestWithFailoverAsync(finalPayload, allowPlainFallbackOnBadRequest: false, cancellationToken);
        using var finalDoc = JsonDocument.Parse(finalBody);
        if (finalDoc.RootElement.TryGetProperty("choices", out var finalChoices) &&
            finalChoices.GetArrayLength() > 0 &&
            finalChoices[0].TryGetProperty("message", out var finalMsg) &&
            finalMsg.TryGetProperty("content", out var finalContent))
        {
            return finalContent.GetString() ?? string.Empty;
        }

        throw new InvalidOperationException("Model provider returned an unexpected response payload without choices[0].message.content.");
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(
        string baseUrl,
        ApiKeyPool? keyPool,
        CancellationToken cancellationToken = default)
    {
        var modelsUrl = BuildModelsUrl(baseUrl);
        var hasKeys = keyPool is not null && (await keyPool.LoadKeysAsync(cancellationToken)).Count > 0;

        if (hasKeys && keyPool is not null)
        {
            return await keyPool.ExecuteWithFailoverAsync(
                (apiKey, ct) => FetchModelsAsync(modelsUrl, apiKey, ct),
                cancellationToken);
        }

        return await FetchModelsAsync(modelsUrl, apiKey: null, cancellationToken);
    }

    private async Task<IReadOnlyList<string>> FetchModelsAsync(string modelsUrl, string? apiKey, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, modelsUrl);
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new ProviderHttpException(resp.StatusCode, FormatHttpError(resp.StatusCode, resp.ReasonPhrase, body));
        }

        using var doc = JsonDocument.Parse(body);
        var list = new List<string>();
        if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
            {
                if (item.TryGetProperty("id", out var idEl))
                {
                    var id = idEl.GetString();
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        list.Add(id);
                    }
                }
            }
        }

        return list.OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task<string> SendCompletionAsync(
        string endpoint,
        string modelId,
        string? apiKey,
        IReadOnlyList<ChatMessage> messages,
        CancellationToken cancellationToken,
        bool? supportsVisionOverride = null)
    {
        var supportsVision = supportsVisionOverride ?? _configAccessor().LlmSupportsVision;
        var payload = new
        {
            model = modelId,
            messages = messages.Select(m => FormatMessagePayload(m, supportsVision)),
            temperature = 0.2
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        using var response = await _http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new ProviderHttpException(
                response.StatusCode,
                FormatHttpError(response.StatusCode, response.ReasonPhrase, body));
        }

        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("choices", out var choices) &&
            choices.GetArrayLength() > 0 &&
            choices[0].TryGetProperty("message", out var msg) &&
            msg.TryGetProperty("content", out var content))
        {
            return content.GetString() ?? string.Empty;
        }

        throw new InvalidOperationException("Model provider returned an unexpected response payload without choices[0].message.content.");
    }

    private static object FormatMessagePayload(ChatMessage message, bool supportsVision)
    {
        if (supportsVision && message.ImagePng is { Length: > 0 } png)
        {
            var dataUrl = $"data:image/png;base64,{Convert.ToBase64String(png)}";
            return new
            {
                role = message.Role,
                content = new object[]
                {
                    new { type = "text", text = message.Content },
                    new { type = "image_url", image_url = new { url = dataUrl } }
                }
            };
        }

        return new { role = message.Role, content = message.Content };
    }

    private static string FormatHttpError(System.Net.HttpStatusCode statusCode, string? reasonPhrase, string body)
    {
        string? detail = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var err) &&
                    err.ValueKind == JsonValueKind.Object &&
                    err.TryGetProperty("message", out var msgEl))
                {
                    detail = msgEl.GetString();
                }
                else if (doc.RootElement.TryGetProperty("message", out var topMsg))
                {
                    detail = topMsg.GetString();
                }
            }
            catch
            {
                // Non-JSON error body; keep generic reason.
            }
        }

        return string.IsNullOrWhiteSpace(detail)
            ? $"LLM provider returned {(int)statusCode} ({reasonPhrase})."
            : $"LLM provider returned {(int)statusCode}: {detail}";
    }

    public static string NormalizeBaseUrl(string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            uri.Host.Equals("api.groq.com", StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/"))
        {
            return "https://api.groq.com/openai/v1";
        }

        return trimmed;
    }

    public static string BuildChatCompletionsUrl(string baseUrl)
    {
        var trimmed = NormalizeBaseUrl(baseUrl);
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            return $"{trimmed}/chat/completions";
        }

        return $"{trimmed}/v1/chat/completions";
    }

    public static string BuildModelsUrl(string baseUrl)
    {
        var trimmed = NormalizeBaseUrl(baseUrl);
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed[..^"/chat/completions".Length] + "/models";
        }

        if (trimmed.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            return $"{trimmed}/models";
        }

        return $"{trimmed}/v1/models";
    }
}
