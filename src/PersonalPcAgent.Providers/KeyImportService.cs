using System.Text.Json;

namespace PersonalPcAgent.Providers;

public enum ManagedKeyProvider
{
    Llm,
    Groq,
    Cartesia,
    Tavily,
    Brave
}

public sealed record KeyImportSummary(
    IReadOnlyDictionary<ManagedKeyProvider, int> ImportedCounts,
    IReadOnlyList<string> UnrecognizedEntries)
{
    public int TotalImported => ImportedCounts.Values.Sum();
}

/// <summary>
/// Parses .env and .json credential files into DPAPI-backed ApiKeyPools without ever echoing or logging plaintext keys.
/// </summary>
public static class KeyImportService
{
    public static async Task<KeyImportSummary> ImportFromFileAsync(
        string filePath,
        IReadOnlyDictionary<ManagedKeyProvider, ApiKeyPool> pools,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            throw new FileNotFoundException("Selected key file could not be found.", filePath);
        }

        var content = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
        var parsed = ParseKeyFileContent(content, Path.GetExtension(filePath), out var unrecognized);

        var counts = new Dictionary<ManagedKeyProvider, int>();
        foreach (var (provider, keys) in parsed)
        {
            if (keys.Count == 0 || !pools.TryGetValue(provider, out var pool))
            {
                continue;
            }

            var before = (await pool.LoadKeysAsync(cancellationToken).ConfigureAwait(false)).Count;
            await pool.AddKeysAsync(keys, cancellationToken).ConfigureAwait(false);
            var after = (await pool.LoadKeysAsync(cancellationToken).ConfigureAwait(false)).Count;
            counts[provider] = Math.Max(0, after - before);
        }

        return new KeyImportSummary(counts, unrecognized);
    }

    public static Dictionary<ManagedKeyProvider, List<string>> ParseKeyFileContent(
        string content,
        string? fileExtension,
        out List<string> unrecognized)
    {
        var result = new Dictionary<ManagedKeyProvider, List<string>>();
        foreach (var p in Enum.GetValues<ManagedKeyProvider>())
        {
            result[p] = [];
        }

        unrecognized = [];
        var trimmed = content.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return result;
        }

        var looksJson = string.Equals(fileExtension, ".json", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.StartsWith('{');

        if (looksJson)
        {
            ParseJson(trimmed, result, unrecognized);
        }
        else
        {
            ParseDotEnv(trimmed, result, unrecognized);
        }

        return result;
    }

    private static void ParseJson(
        string json,
        Dictionary<ManagedKeyProvider, List<string>> result,
        List<string> unrecognized)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (TryMapProvider(prop.Name, out var provider))
            {
                CollectJsonKeys(prop.Value, result[provider]);
            }
            else if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                // Support nested sections like { "keys": { "tavily": "..." } }
                foreach (var nested in prop.Value.EnumerateObject())
                {
                    if (TryMapProvider(nested.Name, out var nestedProvider))
                    {
                        CollectJsonKeys(nested.Value, result[nestedProvider]);
                    }
                    else
                    {
                        unrecognized.Add(nested.Name);
                    }
                }
            }
            else
            {
                unrecognized.Add(prop.Name);
            }
        }
    }

    private static void CollectJsonKeys(JsonElement element, List<string> target)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                AddSplitKeys(element.GetString(), target);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        AddSplitKeys(item.GetString(), target);
                    }
                }
                break;
            case JsonValueKind.Object:
                foreach (var child in element.EnumerateObject())
                {
                    if (child.Name is "apiKey" or "api_key" or "key" or "keys" or "value")
                    {
                        CollectJsonKeys(child.Value, target);
                    }
                }
                break;
        }
    }

    private static void ParseDotEnv(
        string text,
        Dictionary<ManagedKeyProvider, List<string>> result,
        List<string> unrecognized)
    {
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith("export ", StringComparison.OrdinalIgnoreCase))
            {
                line = line[7..].TrimStart();
            }

            var eqIdx = line.IndexOf('=');
            if (eqIdx <= 0)
            {
                continue;
            }

            var name = line[..eqIdx].Trim();
            var value = StripQuotes(line[(eqIdx + 1)..].Trim());
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (TryMapProvider(name, out var provider))
            {
                AddSplitKeys(value, result[provider]);
            }
            else
            {
                unrecognized.Add(name);
            }
        }
    }

    private static void AddSplitKeys(string? raw, List<string> target)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        foreach (var part in raw.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var clean = part.Trim();
            if (!string.IsNullOrEmpty(clean) && !target.Contains(clean, StringComparer.Ordinal))
            {
                target.Add(clean);
            }
        }
    }

    private static string StripQuotes(string value)
    {
        if (value.Length >= 2 &&
            ((value.StartsWith('"') && value.EndsWith('"')) ||
             (value.StartsWith('\'') && value.EndsWith('\''))))
        {
            return value[1..^1];
        }

        return value;
    }

    private static bool TryMapProvider(string rawName, out ManagedKeyProvider provider)
    {
        var normalized = rawName.Trim().ToLowerInvariant().Replace("-", "_");
        switch (normalized)
        {
            case "llm":
            case "llm_key":
            case "llm_keys":
            case "llm_api_key":
            case "openai":
            case "openai_key":
            case "openai_keys":
            case "openai_api_key":
            case "openrouter_api_key":
            case "anthropic_api_key":
            case "gemini_api_key":
                provider = ManagedKeyProvider.Llm;
                return true;

            case "groq":
            case "groq_key":
            case "groq_keys":
            case "groq_api_key":
            case "groq_stt_key":
            case "groq_stt_keys":
                provider = ManagedKeyProvider.Groq;
                return true;

            case "cartesia":
            case "cartesia_key":
            case "cartesia_keys":
            case "cartesia_api_key":
            case "cartesia_tts_key":
            case "cartesia_tts_keys":
                provider = ManagedKeyProvider.Cartesia;
                return true;

            case "tavily":
            case "tavily_key":
            case "tavily_keys":
            case "tavily_api_key":
                provider = ManagedKeyProvider.Tavily;
                return true;

            case "brave":
            case "brave_key":
            case "brave_keys":
            case "brave_api_key":
            case "brave_search_api_key":
                provider = ManagedKeyProvider.Brave;
                return true;

            default:
                provider = default;
                return false;
        }
    }
}
