using System.Text.RegularExpressions;

namespace PersonalPcAgent.Security;

/// <summary>
/// Redacts tokens, API keys, passwords and private keys before logging or persistence.
/// </summary>
public static partial class SensitiveDataRedactor
{
    private const string RedactedMarker = "[REDACTED]";

    private static readonly Regex[] SecretValuePatterns =
    [
        BearerRegex(),
        OpenAiKeyRegex(),
        GroqKeyRegex(),
        TavilyKeyRegex(),
        BraveKeyRegex(),
        GoogleKeyRegex(),
        GitHubTokenRegex(),
        KeyValueSecretRegex(),
        PrivateKeyBlockRegex()
    ];

    public static string Redact(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var result = input;
        foreach (var regex in SecretValuePatterns)
        {
            result = regex.Replace(result, m =>
            {
                if (m.Groups["prefix"].Success)
                {
                    return m.Groups["prefix"].Value + RedactedMarker;
                }

                return RedactedMarker;
            });
        }

        return result;
    }

    public static IReadOnlyDictionary<string, object?> RedactDictionary(IReadOnlyDictionary<string, object?>? properties)
    {
        if (properties is null || properties.Count == 0)
        {
            return new Dictionary<string, object?>();
        }

        var output = new Dictionary<string, object?>(properties.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in properties)
        {
            if (IsSensitiveKeyName(key))
            {
                output[key] = RedactedMarker;
            }
            else if (value is string str)
            {
                output[key] = Redact(str);
            }
            else
            {
                output[key] = value;
            }
        }

        return output;
    }

    private static bool IsSensitiveKeyName(string key) =>
        key.Contains("password", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("token", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("apikey", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("api_key", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("tavily", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("brave", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("groq", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("cartesia", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("authorization", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("cookie", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"(?<prefix>Bearer\s+)[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"\bsk-[A-Za-z0-9_\-]{16,}\b")]
    private static partial Regex OpenAiKeyRegex();

    [GeneratedRegex(@"\bgsk_[A-Za-z0-9_\-]{16,}\b")]
    private static partial Regex GroqKeyRegex();

    [GeneratedRegex(@"\btvly-[A-Za-z0-9_\-]{12,}\b")]
    private static partial Regex TavilyKeyRegex();

    [GeneratedRegex(@"\bBSA[A-Za-z0-9_\-]{16,}\b")]
    private static partial Regex BraveKeyRegex();

    [GeneratedRegex(@"\bAIza[0-9A-Za-z\-_]{20,}\b")]
    private static partial Regex GoogleKeyRegex();

    [GeneratedRegex(@"\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{20,}\b")]
    private static partial Regex GitHubTokenRegex();

    [GeneratedRegex(@"(?<prefix>(?:api_key|apikey|password|secret|token|client_secret|tavily_api_key|brave_api_key|groq_api_key|cartesia_api_key|llm_api_key)\s*[:=]\s*[""']?)[^""'\s,;]+", RegexOptions.IgnoreCase)]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----", RegexOptions.IgnoreCase)]
    private static partial Regex PrivateKeyBlockRegex();
}
