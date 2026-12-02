using System.Net;
using System.Text.Json;
using PersonalPcAgent.Core.Interfaces;

namespace PersonalPcAgent.Providers;

public sealed class ProviderHttpException : Exception
{
    public HttpStatusCode StatusCode { get; }

    public ProviderHttpException(HttpStatusCode statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}

/// <summary>
/// Thread-safe rotating API key pool backed by DPAPI ISecretStore with rate-limit cooldowns.
/// </summary>
public sealed class ApiKeyPool
{
    private readonly string _secretKeyName;
    private readonly ISecretStore _secretStore;
    private readonly IStructuredLogger _logger;
    private readonly object _sync = new();
    private readonly Dictionary<string, DateTimeOffset> _cooldownUntil = new(StringComparer.Ordinal);
    private readonly HashSet<string> _invalidKeys = new(StringComparer.Ordinal);
    private int _nextIndex;
    private volatile int _cachedKeyCount;

    public bool HasAnyKey => _cachedKeyCount > 0;

    public ApiKeyPool(string secretKeyName, ISecretStore secretStore, IStructuredLogger logger)
    {
        _secretKeyName = secretKeyName;
        _secretStore = secretStore;
        _logger = logger;
    }

    public async Task SaveKeysAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default)
    {
        var cleaned = keys
            .Select(k => k.Trim())
            .Where(k => !string.IsNullOrEmpty(k))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        lock (_sync)
        {
            _cooldownUntil.Clear();
            _invalidKeys.Clear();
            _nextIndex = 0;
        }

        if (cleaned.Count == 0)
        {
            _cachedKeyCount = 0;
            await _secretStore.DeleteSecretAsync(_secretKeyName, cancellationToken).ConfigureAwait(false);
            return;
        }

        _cachedKeyCount = cleaned.Count;
        var json = JsonSerializer.Serialize(cleaned);
        await _secretStore.SaveSecretAsync(_secretKeyName, json, cancellationToken).ConfigureAwait(false);
    }

    public async Task AddKeysAsync(IEnumerable<string> newKeys, CancellationToken cancellationToken = default)
    {
        var existing = await LoadKeysAsync(cancellationToken).ConfigureAwait(false);
        var merged = existing.Concat(newKeys);
        await SaveKeysAsync(merged, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> RemoveKeyAtAsync(int index, CancellationToken cancellationToken = default)
    {
        var existing = (await LoadKeysAsync(cancellationToken).ConfigureAwait(false)).ToList();
        if (index < 0 || index >= existing.Count)
        {
            return false;
        }

        existing.RemoveAt(index);
        await SaveKeysAsync(existing, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public Task ClearKeysAsync(CancellationToken cancellationToken = default) =>
        SaveKeysAsync([], cancellationToken);

    public async Task<IReadOnlyList<string>> LoadKeysAsync(CancellationToken cancellationToken = default)
    {
        var raw = await _secretStore.ReadSecretAsync(_secretKeyName, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
        {
            _cachedKeyCount = 0;
            return [];
        }

        try
        {
            var keys = JsonSerializer.Deserialize<List<string>>(raw) ?? [];
            _cachedKeyCount = keys.Count;
            return keys;
        }
        catch
        {
            // Support single raw key string if saved manually.
            _cachedKeyCount = 1;
            return [raw.Trim()];
        }
    }

    public async Task<IReadOnlyList<string>> GetMaskedKeysAsync(CancellationToken cancellationToken = default)
    {
        var keys = await LoadKeysAsync(cancellationToken);
        return keys.Select(MaskKey).ToList();
    }

    public async Task<T> ExecuteWithFailoverAsync<T>(
        Func<string, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        var keys = await LoadKeysAsync(cancellationToken);
        if (keys.Count == 0)
        {
            throw new InvalidOperationException($"No API keys configured for '{_secretKeyName}'.");
        }

        Exception? lastError = null;
        var attempts = keys.Count;

        for (var i = 0; i < attempts; i++)
        {
            var key = PickNextKey(keys);
            if (key is null)
            {
                break;
            }

            try
            {
                return await operation(key, cancellationToken);
            }
            catch (ProviderHttpException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                MarkCooldown(key, TimeSpan.FromSeconds(60));
                _logger.Warn("KeyPool", $"Key {MaskKey(key)} hit 429 rate limit on '{_secretKeyName}'; rotating.");
                lastError = ex;
            }
            catch (ProviderHttpException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.PaymentRequired)
            {
                MarkInvalid(key);
                _logger.Warn("KeyPool", $"Key {MaskKey(key)} rejected ({(int)ex.StatusCode}) on '{_secretKeyName}'; rotating.");
                lastError = ex;
            }
        }

        throw lastError ?? new InvalidOperationException($"All configured keys for '{_secretKeyName}' are currently rate-limited or invalid.");
    }

    private string? PickNextKey(IReadOnlyList<string> keys)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_sync)
        {
            for (var offset = 0; offset < keys.Count; offset++)
            {
                var idx = (_nextIndex + offset) % keys.Count;
                var candidate = keys[idx];
                if (_invalidKeys.Contains(candidate))
                {
                    continue;
                }

                if (_cooldownUntil.TryGetValue(candidate, out var until) && until > now)
                {
                    continue;
                }

                _nextIndex = (idx + 1) % keys.Count;
                return candidate;
            }

            return null;
        }
    }

    private void MarkCooldown(string key, TimeSpan duration)
    {
        lock (_sync)
        {
            _cooldownUntil[key] = DateTimeOffset.UtcNow.Add(duration);
        }
    }

    private void MarkInvalid(string key)
    {
        lock (_sync)
        {
            _invalidKeys.Add(key);
        }
    }

    public static string MaskKey(string key) =>
        key.Length <= 8 ? "****" : $"{key[..4]}...{key[^4..]}";
}
