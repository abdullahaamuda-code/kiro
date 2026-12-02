using System.Text.RegularExpressions;
using Microsoft.Playwright;
using PersonalPcAgent.Core.Interfaces;

namespace PersonalPcAgent.Providers;

/// <summary>
/// Isolated Playwright .NET browser adapter (Phase 5).
/// Lazy-launches an isolated context (no personal cookies/profiles) in headless or visible headed mode,
/// resets and relaunches if mode switches, refuses CAPTCHA/anti-bot bypass, and wraps extracted text in <untrusted_web_content>.
/// </summary>
public sealed partial class PlaywrightBrowserAdapter : IBrowserAdapter
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private IBrowserContext? _context;
    private IPage? _page;
    private bool? _isHeadless;

    public bool? CurrentHeadlessMode => _isHeadless;

    public async Task<BrowserPageSnapshot> NavigateAsync(string url, bool headless = true, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Only http and https URLs are permitted for browser.navigate.", nameof(url));
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var page = await EnsurePageAsync(headless, cancellationToken);
            var response = await page.GotoAsync(uri.ToString(), new PageGotoOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = 20_000
            });

            if (response is not null && response.Status >= 400)
            {
                throw new InvalidOperationException($"Browser navigation returned HTTP {response.Status} for '{uri}'.");
            }

            return await CaptureSnapshotCoreAsync(page);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<BrowserPageSnapshot> ReadPageAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_page is null || _page.IsClosed)
            {
                throw new InvalidOperationException("No active browser page is open; call browser.navigate first.");
            }

            return await CaptureSnapshotCoreAsync(_page);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<BrowserActionResult> ClickAsync(string selectorOrText, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selectorOrText);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_page is null || _page.IsClosed)
            {
                throw new InvalidOperationException("No active browser page is open; call browser.navigate first.");
            }

            var html = await _page.ContentAsync();
            ThrowIfCaptchaDetected(html);

            var locator = _page.Locator(selectorOrText).First;
            if (await locator.CountAsync() == 0)
            {
                locator = _page.GetByRole(AriaRole.Button, new() { Name = selectorOrText }).First;
            }
            if (await locator.CountAsync() == 0)
            {
                locator = _page.GetByRole(AriaRole.Link, new() { Name = selectorOrText }).First;
            }

            await locator.ClickAsync(new LocatorClickOptions { Timeout = 10_000 });
            await _page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new PageWaitForLoadStateOptions { Timeout = 10_000 });

            var title = await _page.TitleAsync();
            return new BrowserActionResult(
                Succeeded: true,
                Url: _page.Url,
                Title: title,
                Summary: $"Clicked '{selectorOrText}' on page '{title}'.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<BrowserActionResult> FillAsync(string selectorOrLabel, string value, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selectorOrLabel);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_page is null || _page.IsClosed)
            {
                throw new InvalidOperationException("No active browser page is open; call browser.navigate first.");
            }

            var html = await _page.ContentAsync();
            ThrowIfCaptchaDetected(html);

            var locator = _page.Locator(selectorOrLabel).First;
            if (await locator.CountAsync() == 0)
            {
                locator = _page.GetByLabel(selectorOrLabel).First;
            }

            await locator.FillAsync(value, new LocatorFillOptions { Timeout = 10_000 });
            var actual = await locator.InputValueAsync(new LocatorInputValueOptions { Timeout = 5_000 });
            var verified = string.Equals(actual, value, StringComparison.Ordinal);

            var title = await _page.TitleAsync();
            return new BrowserActionResult(
                Succeeded: verified,
                Url: _page.Url,
                Title: title,
                Summary: verified
                    ? $"Filled '{selectorOrLabel}' and verified input value."
                    : $"Filled '{selectorOrLabel}', but value verification differed.",
                ErrorCode: verified ? null : "VERIFICATION_FAILED");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<BrowserActionResult> CaptureScreenshotAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_page is null || _page.IsClosed)
            {
                throw new InvalidOperationException("No active browser page is open; call browser.navigate first.");
            }

            var pngBytes = await _page.ScreenshotAsync(new PageScreenshotOptions
            {
                Type = ScreenshotType.Png,
                FullPage = false
            });
            var title = await _page.TitleAsync();
            return new BrowserActionResult(
                Succeeded: pngBytes.Length > 8,
                Url: _page.Url,
                Title: title,
                Summary: $"Captured page screenshot for '{title}' ({pngBytes.Length} bytes).",
                ScreenshotPng: pngBytes);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<IPage> EnsurePageAsync(bool headless, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await EnsureModeCompatibilityAsync(headless);

        if (_page is not null && !_page.IsClosed)
        {
            return _page;
        }

        _playwright ??= await Playwright.CreateAsync();

        if (_browser is null || !_browser.IsConnected)
        {
            _browser = await LaunchIsolatedBrowserAsync(_playwright, headless);
        }

        _isHeadless = headless;
        _context ??= await _browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 1280, Height = 800 },
            IgnoreHTTPSErrors = false
        });

        _page = await _context.NewPageAsync();
        return _page;
    }

    internal void SetCurrentModeForTesting(bool headless) => _isHeadless = headless;

    internal async Task<bool> EnsureModeCompatibilityAsync(bool requestedHeadless, Func<Task>? onResetOverride = null)
    {
        if (_isHeadless.HasValue && _isHeadless.Value != requestedHeadless)
        {
            if (onResetOverride is not null)
            {
                await onResetOverride();
            }
            else
            {
                await ResetBrowserSessionAsync();
            }

            _isHeadless = null;
            return true;
        }

        return false;
    }

    private async Task ResetBrowserSessionAsync()
    {
        try { if (_context is not null) await _context.CloseAsync(); } catch { /* ignore */ }
        try { if (_browser is not null) await _browser.CloseAsync(); } catch { /* ignore */ }
        _page = null;
        _context = null;
        _browser = null;
        _isHeadless = null;
    }

    internal static IReadOnlyList<BrowserTypeLaunchOptions> BuildLaunchOptionsChain(bool headless) =>
    [
        new BrowserTypeLaunchOptions { Headless = headless },
        new BrowserTypeLaunchOptions { Channel = "msedge", Headless = headless },
        new BrowserTypeLaunchOptions { Channel = "chrome", Headless = headless }
    ];

    private static async Task<IBrowser> LaunchIsolatedBrowserAsync(IPlaywright playwright, bool headless)
    {
        Exception? lastError = null;
        foreach (var options in BuildLaunchOptionsChain(headless))
        {
            try
            {
                return await playwright.Chromium.LaunchAsync(options);
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        throw lastError ?? new InvalidOperationException("Failed to launch isolated Playwright browser.");
    }

    private static async Task<BrowserPageSnapshot> CaptureSnapshotCoreAsync(IPage page)
    {
        var html = await page.ContentAsync();
        ThrowIfCaptchaDetected(html);

        var title = await page.TitleAsync();
        var bodyText = await page.InnerTextAsync("body");
        var normalized = WhitespaceRegex().Replace(bodyText ?? string.Empty, " ").Trim();
        if (normalized.Length > 6000)
        {
            normalized = normalized[..6000] + "\n[Truncated]";
        }

        var url = page.Url;
        var envelope = WrapUntrustedContent(url, title, normalized);
        return new BrowserPageSnapshot(url, title, envelope, DateTimeOffset.UtcNow);
    }

    public static void ThrowIfCaptchaDetected(string htmlOrText)
    {
        if (string.IsNullOrEmpty(htmlOrText))
        {
            return;
        }

        if (htmlOrText.Contains("cf-turnstile", StringComparison.OrdinalIgnoreCase) ||
            htmlOrText.Contains("g-recaptcha", StringComparison.OrdinalIgnoreCase) ||
            htmlOrText.Contains("h-captcha", StringComparison.OrdinalIgnoreCase) ||
            htmlOrText.Contains("verify you are human", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("CAPTCHA or anti-bot gate detected; automated bypass is disabled.");
        }
    }

    public static string WrapUntrustedContent(string url, string title, string text) =>
        $"<untrusted_web_content source=\"{url}\" title=\"{title}\">\n{text}\n</untrusted_web_content>";

    public async ValueTask DisposeAsync()
    {
        try { if (_context is not null) await _context.CloseAsync(); } catch { /* ignore */ }
        try { if (_browser is not null) await _browser.CloseAsync(); } catch { /* ignore */ }
        try { _playwright?.Dispose(); } catch { /* ignore */ }
        _page = null;
        _context = null;
        _browser = null;
        _playwright = null;
        _isHeadless = null;
        _gate.Dispose();
    }

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex WhitespaceRegex();
}
