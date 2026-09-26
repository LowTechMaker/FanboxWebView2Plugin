using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using SceneGallery.PluginCommon;

namespace SceneGallery.Plugin.FanboxWebView2;

internal sealed record FanboxNavigationResult(
    bool Ok,
    int Status,
    string? ContentType,
    string? Body);

internal sealed class FanboxNavigator : IFanboxNavigator
{
    private sealed record ApiDocument(string? Href, string? ContentType, string? Text);

    private static readonly TimeSpan NavigationTimeout = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan ChallengeTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Shortest gap between two outbound fetches. Every fetch here is a full
    /// browser page load against someone else's service, so it is paced rather
    /// than issued as fast as the library can be walked.
    /// </summary>
    internal static readonly TimeSpan MinRequestInterval = TimeSpan.FromSeconds(1);

    /// <summary>Spread on top of the interval, so the pattern is not perfectly regular.</summary>
    internal static readonly TimeSpan MaxJitter = TimeSpan.FromSeconds(1);

    private readonly IFanboxWebViewHost _host;
    private readonly Action<string> _log;

    /// <summary>
    /// Shared by every outbound call on this navigator. The interactive
    /// challenge window is deliberately outside it: that one is driven by the
    /// user, and making a login wait would be nonsense.
    /// </summary>
    private readonly RateLimiter _rateLimiter = new(MinRequestInterval, MaxJitter);
    private readonly Func<CancellationToken, Task<IDisposable>> _acquire;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    internal FanboxNavigator(IFanboxWebViewHost host, Action<string> log,
        Func<CancellationToken, Task<IDisposable>>? acquire = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _host = host;
        _log = log;
        _acquire = acquire ?? _rateLimiter.AcquireAsync;
        _delay = delay ?? Task.Delay;
    }

    public async Task<bool> NavigateAsync(string url, CancellationToken ct)
    {
        await _host.EnsureInitializedAsync().ConfigureAwait(false);
        using (await _acquire(ct).ConfigureAwait(false))
        {
            return await _host.RunOnWebViewThread(
                webView => NavigateAndWaitAsync(webView, url, ct)).ConfigureAwait(false);
        }
    }

    public async Task<string?> FetchPostPageSnapshotJsonAsync(string postUrl, CancellationToken ct)
    {
        if (!await NavigateAsync(postUrl, ct).ConfigureAwait(false))
            return null;

        var dismissed = await _host.RunOnWebViewThread(DismissAgeGateIfPresentAsync).ConfigureAwait(false);
        if (dismissed)
            await _delay(TimeSpan.FromMilliseconds(1500), ct).ConfigureAwait(false);

        return await _host.RunOnWebViewThread(ReadPostPageSnapshotJsonAsync).ConfigureAwait(false);
    }

    public async Task<FanboxNavigationResult> FetchApiViaNavigationAsync(
        string apiUrl,
        string originUrl,
        CancellationToken ct)
    {
        using (await _acquire(ct).ConfigureAwait(false))
        {
            return await _host.RunOnWebViewThread(
                webView => FetchApiViaNavigationAsync(webView, apiUrl, originUrl, ct)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Shows the interactive browser until the API probe succeeds, the caller cancels,
    /// or the challenge timeout elapses.
    /// </summary>
    /// <param name="pageUrl">The FANBOX page displayed for interactive setup.</param>
    /// <param name="ct">The caller's cancellation token.</param>
    /// <param name="probeAsync">
    /// Invoked after each polling delay with a token linked to caller cancellation and
    /// the challenge timeout. The callback returns <see langword="true"/> only when the
    /// target API is usable and must propagate cancellation from the supplied token.
    /// </param>
    public async Task<bool> ShowBrowserForChallengeAsync(
        string pageUrl,
        CancellationToken ct,
        Func<CancellationToken, Task<bool>> probeAsync)
    {
        await _host.ShowChallengeWindowAsync(pageUrl).ConfigureAwait(false);

        using var timeout = new CancellationTokenSource(ChallengeTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        try
        {
            while (!linked.Token.IsCancellationRequested)
            {
                await _delay(TimeSpan.FromSeconds(2), linked.Token).ConfigureAwait(false);
                if (await probeAsync(linked.Token).ConfigureAwait(false))
                    return true;
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            _log($"Fanbox WebView2 browser challenge timed out after {ChallengeTimeout.TotalMinutes:0} minutes.");
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(
                "Fanbox WebView2 browser challenge was canceled by the caller.",
                ex,
                ct);
        }
        finally
        {
            await _host.HideChallengeWindowAsync().ConfigureAwait(false);
        }

        return false;
    }

    private static async Task<bool> NavigateAndWaitAsync(CoreWebView2 webView, string url, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>();
        using var cancelReg = ct.Register(() => tcs.TrySetCanceled(ct));
        using var timeout = new CancellationTokenSource(NavigationTimeout);
        using var timeoutReg = timeout.Token.Register(() => tcs.TrySetResult(false));

        void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
            => tcs.TrySetResult(args.IsSuccess);

        webView.NavigationCompleted += OnNavigationCompleted;
        try
        {
            webView.Navigate(url);
            return await tcs.Task;
        }
        finally
        {
            webView.NavigationCompleted -= OnNavigationCompleted;
        }
    }

    private static async Task<bool> DismissAgeGateIfPresentAsync(CoreWebView2 webView)
    {
        var script = """
            (() => {
              const modal = document.querySelector('[class*="ConfirmAdultContentModal"]');
              if (!modal) return false;
              const btns = modal.querySelectorAll('button');
              for (const btn of btns) {
                const t = btn.textContent.trim();
                if (t === '是' || t === 'Yes' || t === 'はい' || t === '表示する') {
                  btn.click();
                  return true;
                }
              }
              return false;
            })();
            """;
        var result = await webView.ExecuteScriptAsync(script);
        return result.Trim() == "true";
    }

    private static async Task<string> ReadPostPageSnapshotJsonAsync(CoreWebView2 webView)
    {
        var script = """
            (() => JSON.stringify({
              href: String(location && location.href ? location.href : ""),
              canonicalUrl: String(document.querySelector('link[rel="canonical"]')?.href || ""),
              openGraphUrl: String(document.querySelector('meta[property="og:url"]')?.content || ""),
              openGraphTitle: String(document.querySelector('meta[property="og:title"]')?.content || ""),
              twitterTitle: String(document.querySelector('meta[name="twitter:title"]')?.content || ""),
              documentTitle: String(document.title || ""),
              openGraphDescription: String(document.querySelector('meta[property="og:description"]')?.content || ""),
              metaDescription: String(document.querySelector('meta[name="description"]')?.content || ""),
              keywords: String(document.querySelector('meta[name="keywords"]')?.content || ""),
              hydrationJson: String(document.getElementById('__NEXT_DATA__')?.textContent || ""),
              text: String(document && document.body ? document.body.innerText : "")
            }))();
            """;
        var scriptResult = await webView.ExecuteScriptAsync(script);
        return FanboxWebViewHost.UnwrapScriptResult(scriptResult);
    }

    private async Task<FanboxNavigationResult> FetchApiViaNavigationAsync(
        CoreWebView2 webView,
        string apiUrl,
        string originUrl,
        CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs>();
        using var cancelReg = ct.Register(() => tcs.TrySetCanceled(ct));

        void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
            => tcs.TrySetResult(args);

        webView.NavigationCompleted += OnNavigationCompleted;
        try
        {
            var origin = originUrl.TrimEnd('/');
            var headers = string.Join("\r\n", [
                "Accept: application/json, text/plain, */*",
                $"Origin: {origin}",
                $"Referer: {origin}/"
            ]);
            var request = _host.CreateWebResourceGetRequest(apiUrl, headers);
            webView.NavigateWithWebResourceRequest(request);
            CoreWebView2NavigationCompletedEventArgs args;
            try
            {
                args = await tcs.Task.WaitAsync(NavigationTimeout, ct);
            }
            catch (TimeoutException)
            {
                return new FanboxNavigationResult(
                    false,
                    0,
                    null,
                    $"Navigation timed out after {NavigationTimeout.TotalSeconds:0} seconds.");
            }

            if (!args.IsSuccess)
                return new FanboxNavigationResult(false, 0, null, $"Navigation failed: {args.WebErrorStatus}");

            var document = await ReadCurrentDocumentAsync(webView);
            var status = args.HttpStatusCode;
            var ok = status is >= 200 and < 300;
            return new FanboxNavigationResult(ok, status, document.ContentType, document.Text ?? "");
        }
        finally
        {
            webView.NavigationCompleted -= OnNavigationCompleted;
        }
    }

    private static async Task<ApiDocument> ReadCurrentDocumentAsync(CoreWebView2 webView)
    {
        var script = """
            (() => JSON.stringify({
              href: String(location && location.href ? location.href : ""),
              contentType: String(document && document.contentType ? document.contentType : ""),
              text: String(document && document.body ? document.body.innerText : "")
            }))();
            """;
        var scriptResult = await webView.ExecuteScriptAsync(script);
        var resultJson = FanboxWebViewHost.UnwrapScriptResult(scriptResult);
        return JsonSerializer.Deserialize<ApiDocument>(resultJson, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
        }) ?? new ApiDocument(null, null, null);
    }
}
