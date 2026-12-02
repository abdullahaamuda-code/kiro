using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PersonalPcAgent.Core.Interfaces;

namespace PersonalPcAgent.Providers;

/// <summary>
/// Multi-provider web search and bounded page-crawl provider.
/// Priority order: Tavily (first-class) -> Brave (first-class) -> SearXNG (optional) -> DuckDuckGo (last fallback).
/// Automatically falls back between providers on rate-limits/errors without throwing raw pop-up errors.
/// Never bypasses CAPTCHAs or anti-bot walls; wraps crawled text as untrusted content.
/// </summary>
public sealed partial class HeadlessWebSearchProvider : IStructuredSearchProvider
{
    public const string TavilyEndpoint = "https://api.tavily.com/search";
    public const string BraveEndpoint = "https://api.search.brave.com/res/v1/web/search";

    private readonly HttpClient _http;
    private readonly Func<ProviderConfig> _configAccessor;
    private readonly ApiKeyPool? _tavilyKeyPool;
    private readonly ApiKeyPool? _braveKeyPool;
    private const int MaxPageBytes = 256 * 1024;

    public string ProviderId => "multi-web-search";
    public SearchReport? LastReport { get; private set; }

    public HeadlessWebSearchProvider(
        HttpClient httpClient,
        Func<ProviderConfig> configAccessor,
        ApiKeyPool? tavilyKeyPool = null,
        ApiKeyPool? braveKeyPool = null)
    {
        _http = httpClient;
        _configAccessor = configAccessor;
        _tavilyKeyPool = tavilyKeyPool;
        _braveKeyPool = braveKeyPool;
    }

    public async Task<IReadOnlyList<string>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken)
    {
        var detailed = await SearchDetailedAsync(query, maxResults, cancellationToken);
        return detailed
            .Select(r => $"[{r.SourceEngine}] {r.Title} — {r.Url}\n{r.Snippet}")
            .ToList();
    }

    public async Task<IReadOnlyList<WebSearchResult>> SearchDetailedAsync(
        string query,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var report = await SearchWithReportAsync(query, maxResults, cancellationToken);
        return report.Results;
    }

    public async Task<SearchReport> SearchWithReportAsync(
        string query,
        int maxResults,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var limit = Math.Clamp(maxResults, 1, 10);
        var cfg = _configAccessor();
        var order = BuildProviderOrder(cfg);
        var attempts = new List<SearchProviderCheckResult>();
        var fallbackNotes = new List<string>();

        foreach (var engine in order)
        {
            var (results, check) = await TryRunEngineAsync(engine, cfg, query, limit, cancellationToken);
            attempts.Add(check);

            if (results.Count > 0)
            {
                var notice = fallbackNotes.Count > 0
                    ? $"{string.Join(" ", fallbackNotes)} Switched to {engine} automatically."
                    : null;
                var okReport = new SearchReport(results, engine, notice, attempts);
                LastReport = okReport;
                return okReport;
            }

            if (!check.Skipped)
            {
                fallbackNotes.Add($"{engine}: {check.Message}");
            }
        }

        var missingKeysHint = (!(_tavilyKeyPool?.HasAnyKey ?? false) && !(_braveKeyPool?.HasAnyKey ?? false))
            ? "Add a Tavily or Brave API key in Settings > Keys for reliable web search."
            : "All configured search providers were unreachable or rate-limited right now.";

        var combinedNotice = fallbackNotes.Count > 0
            ? $"{string.Join(" ", fallbackNotes)} {missingKeysHint}"
            : missingKeysHint;

        var emptyReport = new SearchReport([], null, combinedNotice.Trim(), attempts);
        LastReport = emptyReport;
        return emptyReport;
    }

    public async Task<SearchProviderCheckResult> TestSingleProviderAsync(
        string engine,
        string query,
        CancellationToken cancellationToken)
    {
        var (_, check) = await TryRunEngineAsync(engine, _configAccessor(), query, 1, cancellationToken);
        return check;
    }

    public async Task<IReadOnlyList<SearchProviderCheckResult>> TestAllProvidersAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var cfg = _configAccessor();
        var engines = new[] { "Tavily", "Brave", "SearXNG", "DuckDuckGo" };
        var results = new List<SearchProviderCheckResult>(engines.Length);

        foreach (var engine in engines)
        {
            var (_, check) = await TryRunEngineAsync(engine, cfg, query, 3, cancellationToken);
            results.Add(check);
        }

        return results;
    }

    private static List<string> BuildProviderOrder(ProviderConfig cfg)
    {
        var canonical = new List<string> { "Tavily", "Brave", "SearXNG", "DuckDuckGo" };
        var preferred = cfg.SearchEngine?.Trim() ?? "Auto";

        if (preferred.Equals("DuckDuckGoHtml", StringComparison.OrdinalIgnoreCase) ||
            preferred.Equals("Auto", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(preferred))
        {
            return canonical;
        }

        var normalized = preferred switch
        {
            var s when s.Equals("Tavily", StringComparison.OrdinalIgnoreCase) => "Tavily",
            var s when s.Equals("Brave", StringComparison.OrdinalIgnoreCase) => "Brave",
            var s when s.Equals("SearXNG", StringComparison.OrdinalIgnoreCase) => "SearXNG",
            var s when s.StartsWith("DuckDuckGo", StringComparison.OrdinalIgnoreCase) => "DuckDuckGo",
            _ => null
        };

        if (normalized is null)
        {
            return canonical;
        }

        var ordered = new List<string> { normalized };
        ordered.AddRange(canonical.Where(x => !x.Equals(normalized, StringComparison.Ordinal)));
        return ordered;
    }

    private async Task<(IReadOnlyList<WebSearchResult> Results, SearchProviderCheckResult Check)> TryRunEngineAsync(
        string engine,
        ProviderConfig cfg,
        string query,
        int limit,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            switch (engine)
            {
                case "Tavily":
                    if (_tavilyKeyPool is null || (await _tavilyKeyPool.LoadKeysAsync(cancellationToken)).Count == 0)
                    {
                        return ([], new SearchProviderCheckResult("Tavily", false, true, "Skipped (no Tavily key configured).", 0, sw.ElapsedMilliseconds));
                    }
                    var tavilyResults = await SearchTavilyAsync(query, limit, cancellationToken);
                    sw.Stop();
                    return tavilyResults.Count > 0
                        ? (tavilyResults, new SearchProviderCheckResult("Tavily", true, false, $"Returned {tavilyResults.Count} result(s).", tavilyResults.Count, sw.ElapsedMilliseconds))
                        : ([], new SearchProviderCheckResult("Tavily", false, false, "Returned 0 results.", 0, sw.ElapsedMilliseconds));

                case "Brave":
                    if (_braveKeyPool is null || (await _braveKeyPool.LoadKeysAsync(cancellationToken)).Count == 0)
                    {
                        return ([], new SearchProviderCheckResult("Brave", false, true, "Skipped (no Brave key configured).", 0, sw.ElapsedMilliseconds));
                    }
                    var braveResults = await SearchBraveAsync(query, limit, cancellationToken);
                    sw.Stop();
                    return braveResults.Count > 0
                        ? (braveResults, new SearchProviderCheckResult("Brave", true, false, $"Returned {braveResults.Count} result(s).", braveResults.Count, sw.ElapsedMilliseconds))
                        : ([], new SearchProviderCheckResult("Brave", false, false, "Returned 0 results.", 0, sw.ElapsedMilliseconds));

                case "SearXNG":
                    if (string.IsNullOrWhiteSpace(cfg.SearXngBaseUrl))
                    {
                        return ([], new SearchProviderCheckResult("SearXNG", false, true, "Skipped (optional URL not set).", 0, sw.ElapsedMilliseconds));
                    }
                    var searxResults = await SearchSearXngAsync(cfg.SearXngBaseUrl, query, limit, cancellationToken);
                    sw.Stop();
                    return searxResults.Count > 0
                        ? (searxResults, new SearchProviderCheckResult("SearXNG", true, false, $"Returned {searxResults.Count} result(s).", searxResults.Count, sw.ElapsedMilliseconds))
                        : ([], new SearchProviderCheckResult("SearXNG", false, false, "Returned 0 results.", 0, sw.ElapsedMilliseconds));

                case "DuckDuckGo":
                    var ddgResults = await SearchDuckDuckGoWithFallbacksAsync(query, limit, cancellationToken);
                    sw.Stop();
                    return ddgResults.Count > 0
                        ? (ddgResults, new SearchProviderCheckResult("DuckDuckGo", true, false, $"Returned {ddgResults.Count} result(s).", ddgResults.Count, sw.ElapsedMilliseconds))
                        : ([], new SearchProviderCheckResult("DuckDuckGo", false, false, "Blocked, rate-limited, or 0 results.", 0, sw.ElapsedMilliseconds));

                default:
                    return ([], new SearchProviderCheckResult(engine, false, true, "Unknown engine.", 0, sw.ElapsedMilliseconds));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ProviderHttpException ex)
        {
            sw.Stop();
            var friendly = ex.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "API key rejected or expired.",
                HttpStatusCode.TooManyRequests => "Rate limit reached.",
                _ => $"HTTP {(int)ex.StatusCode} error."
            };
            return ([], new SearchProviderCheckResult(engine, false, false, friendly, 0, sw.ElapsedMilliseconds));
        }
        catch (Exception ex)
        {
            sw.Stop();
            return ([], new SearchProviderCheckResult(engine, false, false, ex.Message, 0, sw.ElapsedMilliseconds));
        }
    }

    private async Task<IReadOnlyList<WebSearchResult>> SearchTavilyAsync(
        string query,
        int limit,
        CancellationToken cancellationToken)
    {
        if (_tavilyKeyPool is null)
        {
            return [];
        }

        return await _tavilyKeyPool.ExecuteWithFailoverAsync(async (apiKey, ct) =>
        {
            var payload = new
            {
                api_key = apiKey,
                query,
                max_results = limit,
                search_depth = "basic"
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, TavilyEndpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };

            using var response = await _http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                throw new ProviderHttpException(response.StatusCode, $"Tavily returned {(int)response.StatusCode}.");
            }

            using var doc = JsonDocument.Parse(body);
            var now = DateTimeOffset.UtcNow;
            var results = new List<WebSearchResult>();
            if (doc.RootElement.TryGetProperty("results", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (results.Count >= limit) break;
                    var title = item.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                    var url = item.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                    var content = item.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
                    if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(url))
                    {
                        results.Add(new WebSearchResult(title.Trim(), url.Trim(), content.Trim(), "Tavily", now));
                    }
                }
            }

            return (IReadOnlyList<WebSearchResult>)results;
        }, cancellationToken);
    }

    private async Task<IReadOnlyList<WebSearchResult>> SearchBraveAsync(
        string query,
        int limit,
        CancellationToken cancellationToken)
    {
        if (_braveKeyPool is null)
        {
            return [];
        }

        return await _braveKeyPool.ExecuteWithFailoverAsync(async (apiKey, ct) =>
        {
            var url = $"{BraveEndpoint}?q={Uri.EscapeDataString(query)}&count={limit}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("X-Subscription-Token", apiKey);
            request.Headers.Add("Accept", "application/json");

            using var response = await _http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                throw new ProviderHttpException(response.StatusCode, $"Brave Search returned {(int)response.StatusCode}.");
            }

            using var doc = JsonDocument.Parse(body);
            var now = DateTimeOffset.UtcNow;
            var results = new List<WebSearchResult>();
            if (doc.RootElement.TryGetProperty("web", out var webEl) &&
                webEl.TryGetProperty("results", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (results.Count >= limit) break;
                    var title = item.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                    var href = item.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                    var desc = item.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
                    if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(href))
                    {
                        results.Add(new WebSearchResult(CleanInlineText(title), href.Trim(), CleanInlineText(desc), "Brave", now));
                    }
                }
            }

            return (IReadOnlyList<WebSearchResult>)results;
        }, cancellationToken);
    }

    private async Task<IReadOnlyList<WebSearchResult>> SearchDuckDuckGoWithFallbacksAsync(
        string query,
        int limit,
        CancellationToken cancellationToken)
    {
        var htmlResults = await SearchDuckDuckGoHtmlAsync(query, limit, cancellationToken);
        if (htmlResults.Count > 0)
        {
            return htmlResults;
        }

        var htmlGetResults = await SearchDuckDuckGoHtmlGetAsync(query, limit, cancellationToken);
        if (htmlGetResults.Count > 0)
        {
            return htmlGetResults;
        }

        var liteResults = await SearchDuckDuckGoLiteAsync(query, limit, cancellationToken);
        if (liteResults.Count > 0)
        {
            return liteResults;
        }

        return await SearchDuckDuckGoInstantAnswerAsync(query, limit, cancellationToken);
    }

    public async Task<string> FetchReadablePageAsync(string url, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Only valid http/https URLs are permitted.", nameof(url));
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) PersonalPcAgent/1.0");

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            throw new InvalidOperationException($"Target page blocked automated access ({(int)response.StatusCode}); stopping without bypassing protections.");
        }

        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            var remaining = MaxPageBytes - (int)ms.Length;
            if (remaining <= 0)
            {
                break;
            }

            ms.Write(buffer, 0, Math.Min(read, remaining));
        }

        var html = Encoding.UTF8.GetString(ms.ToArray());
        if (LooksLikeBotChallenge(html))
        {
            throw new InvalidOperationException("Target page returned a CAPTCHA/anti-bot verification gate; stopping without bypassing.");
        }

        var cleanText = StripHtmlToReadableText(html);
        if (cleanText.Length > 8000)
        {
            cleanText = cleanText[..8000] + "\n[Truncated]";
        }

        return $"<untrusted_web_content url=\"{WebUtility.HtmlEncode(uri.AbsoluteUri)}\">\n{cleanText}\n</untrusted_web_content>";
    }

    private async Task<IReadOnlyList<WebSearchResult>> SearchDuckDuckGoHtmlAsync(
        string query,
        int limit,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://html.duckduckgo.com/html/")
        {
            Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("q", query)])
        };
        AddBrowserHeaders(request, "https://html.duckduckgo.com/");

        using var response = await _http.SendAsync(request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden or HttpStatusCode.Accepted)
        {
            return [];
        }

        var html = await response.Content.ReadAsStringAsync(cancellationToken);
        if (LooksLikeBotChallenge(html))
        {
            return [];
        }

        return ParseDuckDuckGoHtml(html, limit);
    }

    private async Task<IReadOnlyList<WebSearchResult>> SearchDuckDuckGoHtmlGetAsync(
        string query,
        int limit,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://html.duckduckgo.com/html/?q={Uri.EscapeDataString(query)}");
        AddBrowserHeaders(request, "https://html.duckduckgo.com/");

        using var response = await _http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.Accepted)
        {
            return [];
        }

        var html = await response.Content.ReadAsStringAsync(cancellationToken);
        if (LooksLikeBotChallenge(html))
        {
            return [];
        }

        return ParseDuckDuckGoHtml(html, limit);
    }

    private async Task<IReadOnlyList<WebSearchResult>> SearchDuckDuckGoLiteAsync(
        string query,
        int limit,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://lite.duckduckgo.com/lite/")
        {
            Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("q", query)])
        };
        AddBrowserHeaders(request, "https://lite.duckduckgo.com/");

        using var response = await _http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.Accepted)
        {
            return [];
        }

        var html = await response.Content.ReadAsStringAsync(cancellationToken);
        if (LooksLikeBotChallenge(html))
        {
            return [];
        }

        return ParseDuckDuckGoLite(html, limit);
    }

    private static void AddBrowserHeaders(HttpRequestMessage request, string referer)
    {
        request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        request.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        request.Headers.TryAddWithoutValidation("Referer", referer);
    }

    public static IReadOnlyList<WebSearchResult> ParseDuckDuckGoHtml(string html, int limit)
    {
        var results = new List<WebSearchResult>();
        var linkMatches = DdgLinkRegex().Matches(html);
        var snippetMatches = DdgSnippetRegex().Matches(html);
        var now = DateTimeOffset.UtcNow;

        for (var i = 0; i < linkMatches.Count && results.Count < limit; i++)
        {
            var attrs = linkMatches[i].Groups["attrs"].Value;
            var hrefMatch = HrefAttrRegex().Match(attrs);
            if (!hrefMatch.Success)
            {
                continue;
            }

            var rawHref = WebUtility.HtmlDecode(hrefMatch.Groups["url"].Value);
            var url = UnwrapDuckDuckGoRedirect(rawHref);
            var title = CleanInlineText(linkMatches[i].Groups["title"].Value);
            var snippet = i < snippetMatches.Count
                ? CleanInlineText(snippetMatches[i].Groups["snippet"].Value)
                : string.Empty;

            if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(url))
            {
                results.Add(new WebSearchResult(title, url, snippet, "DuckDuckGoHtml", now));
            }
        }

        return results;
    }

    public static IReadOnlyList<WebSearchResult> ParseDuckDuckGoLite(string html, int limit)
    {
        var results = new List<WebSearchResult>();
        var linkMatches = DdgLiteLinkRegex().Matches(html);
        var snippetMatches = DdgLiteSnippetRegex().Matches(html);
        var now = DateTimeOffset.UtcNow;

        for (var i = 0; i < linkMatches.Count && results.Count < limit; i++)
        {
            var attrs = linkMatches[i].Groups["attrs"].Value;
            var hrefMatch = HrefAttrRegex().Match(attrs);
            if (!hrefMatch.Success)
            {
                continue;
            }

            var rawHref = WebUtility.HtmlDecode(hrefMatch.Groups["url"].Value);
            var url = UnwrapDuckDuckGoRedirect(rawHref);
            var title = CleanInlineText(linkMatches[i].Groups["title"].Value);
            var snippet = i < snippetMatches.Count
                ? CleanInlineText(snippetMatches[i].Groups["snippet"].Value)
                : string.Empty;

            if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(url))
            {
                results.Add(new WebSearchResult(title, url, snippet, "DuckDuckGoLite", now));
            }
        }

        return results;
    }

    private async Task<IReadOnlyList<WebSearchResult>> SearchDuckDuckGoInstantAnswerAsync(
        string query,
        int limit,
        CancellationToken cancellationToken)
    {
        var url = $"https://api.duckduckgo.com/?q={Uri.EscapeDataString(query)}&format=json&no_html=1&skip_disambig=1";
        using var response = await _http.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return [];
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(json);
        var now = DateTimeOffset.UtcNow;
        var results = new List<WebSearchResult>();

        var abstractText = doc.RootElement.TryGetProperty("AbstractText", out var absEl) ? absEl.GetString() : null;
        var abstractUrl = doc.RootElement.TryGetProperty("AbstractURL", out var absUrlEl) ? absUrlEl.GetString() : null;
        var heading = doc.RootElement.TryGetProperty("Heading", out var headEl) ? headEl.GetString() : null;

        if (!string.IsNullOrWhiteSpace(abstractText) && !string.IsNullOrWhiteSpace(abstractUrl))
        {
            results.Add(new WebSearchResult(heading ?? query, abstractUrl, abstractText, "DuckDuckGoInstant", now));
        }

        if (doc.RootElement.TryGetProperty("RelatedTopics", out var topics) && topics.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in topics.EnumerateArray())
            {
                if (results.Count >= limit) break;
                if (item.TryGetProperty("Text", out var txtEl) && item.TryGetProperty("FirstURL", out var urlEl))
                {
                    var text = txtEl.GetString();
                    var link = urlEl.GetString();
                    if (!string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(link))
                    {
                        results.Add(new WebSearchResult(text.Split(" - ")[0], link, text, "DuckDuckGoInstant", now));
                    }
                }
            }
        }

        return results;
    }

    private async Task<IReadOnlyList<WebSearchResult>> SearchSearXngAsync(
        string baseUrl,
        string query,
        int limit,
        CancellationToken cancellationToken)
    {
        var url = $"{baseUrl.TrimEnd('/')}/search?q={Uri.EscapeDataString(query)}&format=json";
        using var response = await _http.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new ProviderHttpException(response.StatusCode, $"SearXNG returned {(int)response.StatusCode}.");
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(json);
        var now = DateTimeOffset.UtcNow;
        var list = new List<WebSearchResult>();

        if (doc.RootElement.TryGetProperty("results", out var resultsEl) && resultsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in resultsEl.EnumerateArray())
            {
                if (list.Count >= limit) break;
                var title = item.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                var href = item.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                var snippet = item.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
                if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(href))
                {
                    list.Add(new WebSearchResult(title, href, snippet, "SearXNG", now));
                }
            }
        }

        return list;
    }

    internal static string StripHtmlToReadableText(string html)
    {
        var noScripts = ScriptStyleRegex().Replace(html, " ");
        var withBreaks = BlockTagRegex().Replace(noScripts, "\n");
        var noTags = AnyTagRegex().Replace(withBreaks, " ");
        var decoded = WebUtility.HtmlDecode(noTags);
        var lines = decoded.Split('\n')
            .Select(l => MultiSpaceRegex().Replace(l, " ").Trim())
            .Where(l => !string.IsNullOrEmpty(l));
        return string.Join("\n", lines);
    }

    private static string UnwrapDuckDuckGoRedirect(string href)
    {
        if (href.StartsWith("//", StringComparison.Ordinal))
        {
            href = "https:" + href;
        }

        if (Uri.TryCreate(href, UriKind.Absolute, out var uri) && uri.Query.Contains("uddg=", StringComparison.OrdinalIgnoreCase))
        {
            var queryParts = uri.Query.TrimStart('?').Split('&');
            foreach (var part in queryParts)
            {
                if (part.StartsWith("uddg=", StringComparison.OrdinalIgnoreCase))
                {
                    return Uri.UnescapeDataString(part[5..]);
                }
            }
        }

        return href;
    }

    private static string CleanInlineText(string htmlFragment) =>
        MultiSpaceRegex().Replace(WebUtility.HtmlDecode(AnyTagRegex().Replace(htmlFragment, " ")), " ").Trim();

    private static bool LooksLikeBotChallenge(string html) =>
        html.Contains("cf-turnstile", StringComparison.OrdinalIgnoreCase) ||
        html.Contains("g-recaptcha", StringComparison.OrdinalIgnoreCase) ||
        html.Contains("anomaly-modal", StringComparison.OrdinalIgnoreCase) ||
        html.Contains("Unfortunately, bots use DuckDuckGo", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"<a\b(?<attrs>[^>]*\bclass=[""'][^""']*\bresult__a\b[^""']*[""'][^>]*)>(?<title>[\s\S]*?)</a>", RegexOptions.IgnoreCase)]
    private static partial Regex DdgLinkRegex();

    [GeneratedRegex(@"<(?:a|div|span)\b[^>]*\bclass=[""'][^""']*\bresult__snippet\b[^""']*[""'][^>]*>(?<snippet>[\s\S]*?)</(?:a|div|span)>", RegexOptions.IgnoreCase)]
    private static partial Regex DdgSnippetRegex();

    [GeneratedRegex(@"<a\b(?<attrs>[^>]*\bclass=[""'][^""']*\bresult-link\b[^""']*[""'][^>]*)>(?<title>[\s\S]*?)</a>", RegexOptions.IgnoreCase)]
    private static partial Regex DdgLiteLinkRegex();

    [GeneratedRegex(@"<td\b[^>]*\bclass=[""'][^""']*\bresult-snippet\b[^""']*[""'][^>]*>(?<snippet>[\s\S]*?)</td>", RegexOptions.IgnoreCase)]
    private static partial Regex DdgLiteSnippetRegex();

    [GeneratedRegex(@"\bhref=[""'](?<url>[^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex HrefAttrRegex();

    [GeneratedRegex(@"<(script|style|noscript|svg)[^>]*>[\s\S]*?</\1>", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptStyleRegex();

    [GeneratedRegex(@"</?(?:p|div|li|br|h[1-6]|tr|section|article)[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockTagRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex AnyTagRegex();

    [GeneratedRegex(@"[ \t]{2,}")]
    private static partial Regex MultiSpaceRegex();
}
