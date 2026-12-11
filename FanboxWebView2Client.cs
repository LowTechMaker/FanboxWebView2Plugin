using Microsoft.Web.WebView2.Core;
using SceneGallery.PluginCore.WebView;
using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.FanboxWebView2;

/// <summary>
/// Fanbox's browser adapter. The WebView2 session itself is the Core <see cref="WebViewPage"/>;
/// this type adds the host profile lease that names its user data folder and releases it
/// only after the page has really torn down.
/// </summary>
internal sealed class FanboxWebView2Client : IFanboxMetadataClient, IFanboxAccountSession, IDisposable
{
    internal const string WindowTitle = "Fanbox - Complete login or challenge";

    /// <summary>
    /// Fanbox's session cookie. Assumed (unverified against the live site) to look like pixiv's
    /// PHPSESSID when signed in: the account's numeric id, an underscore, then a secret. Only that
    /// shape counts as signed in; the value is compared here and never logged or returned.
    /// </summary>
    internal const string SessionCookie = "FANBOXSESSID";

    private const string CookieUrl = "https://www.fanbox.cc/";

    private readonly WebViewPage _page;
    private readonly IBrowserProfileLease _lease;
    private readonly FanboxApiClient _apiClient;
    private int _leaseReleased;

    public FanboxWebView2Client(IBrowserProfileLease lease, RateLimiter rateLimiter, Action<string> log)
        : this(new WebViewPage(lease.UserDataFolder, "Fanbox", WindowTitle, log), lease, rateLimiter, log)
    {
    }

    internal FanboxWebView2Client(WebViewPage page, IBrowserProfileLease lease, RateLimiter rateLimiter, Action<string> log)
    {
        _page = page;
        _lease = lease;
        _apiClient = new FanboxApiClient(new FanboxNavigator(_page, log), rateLimiter, log,
            _page.BeginOperation, _page.EndOperation, new FanboxApiProbe(_page, log).FetchAsync);
    }

    public static bool IsAvailable() => WebViewPage.IsAvailable();

    public async Task<FanboxCreatorData?> FetchCreatorAsync(string creatorId, CancellationToken ct)
        => await _apiClient.FetchCreatorAsync(creatorId, ct).ConfigureAwait(false);

    public async Task<FanboxPostData?> FetchPostAsync(
        FanboxPostKey key,
        IReadOnlyList<string> creatorCandidates,
        CancellationToken ct,
        bool retryOnFailure = true)
        => await _apiClient.FetchPostAsync(key, creatorCandidates, ct, retryOnFailure).ConfigureAwait(false);

    public bool IsShared => _lease.IsShared;

    public Task<bool> HasSessionAsync(CancellationToken ct)
        => RunAsync(HasSignedInCookieAsync).WaitAsync(ct);

    public void BeginOperation() => _page.BeginOperation();

    public void EndOperation() => _page.EndOperation();

    public async Task ShowLoginWindowAsync(string url)
    {
        await _page.EnsureInitializedAsync().ConfigureAwait(false);
        await _page.ShowChallengeWindowAsync(url).ConfigureAwait(false);
    }

    public Task HideLoginWindowAsync() => _page.HideChallengeWindowAsync();

    public Task DeleteCookiesAsync(CancellationToken ct)
        => RunAsync(webView =>
        {
            // The profile is shared: drop the sign-in and leave the rest of its browsing data alone.
            webView.CookieManager.DeleteAllCookies();
            return Task.FromResult(true);
        }).WaitAsync(ct);

    public Task ClearBrowsingDataAsync(CancellationToken ct)
        => RunAsync(async webView =>
        {
            await webView.Profile.ClearBrowsingDataAsync();
            return true;
        }).WaitAsync(ct);

    /// <summary>Whether <paramref name="value"/> has the signed-in shape: digits, an underscore, then at least one character.</summary>
    internal static bool IsSignedInSessionValue(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        var separator = value.IndexOf('_');
        return separator > 0 && separator < value.Length - 1
               && value.AsSpan(0, separator).IndexOfAnyExceptInRange('0', '9') < 0;
    }

    private static async Task<bool> HasSignedInCookieAsync(CoreWebView2 webView)
    {
        var cookies = await webView.CookieManager.GetCookiesAsync(CookieUrl);
        return cookies.Any(cookie => cookie.Name.Equals(SessionCookie, StringComparison.Ordinal)
                                     && IsSignedInSessionValue(cookie.Value));
    }

    private async Task<T> RunAsync<T>(Func<CoreWebView2, Task<T>> action)
    {
        await _page.EnsureInitializedAsync().ConfigureAwait(false);
        _page.BeginOperation();
        try
        {
            return await _page.RunOnWebViewThread(action).ConfigureAwait(false);
        }
        finally
        {
            _page.EndOperation();
        }
    }

    public void Dispose() => Dispose(WebViewPage.DisposeDrainTimeout);

    internal void Dispose(TimeSpan remainingTime)
    {
        var deadline = new DisposalDeadline(remainingTime);
        var completion = BeginDispose(deadline);
        deadline.Wait(completion);
    }

    /// <summary>Returns actual teardown completion (page closed, then profile lease released), even when the caller has exhausted its wait budget.</summary>
    internal Task BeginDispose(DisposalDeadline deadline)
    {
        var pageClosed = _page.BeginDispose(deadline);
        return ReleaseLeaseAfterAsync(pageClosed);
    }

    private async Task ReleaseLeaseAfterAsync(Task pageClosed)
    {
        try
        {
            await pageClosed.ConfigureAwait(false);
        }
        finally
        {
            // The host may move or delete the profile only while nobody holds it; the browser process
            // must be gone first, so the lease outlives the page.
            if (Interlocked.Exchange(ref _leaseReleased, 1) == 0)
                await _lease.DisposeAsync().ConfigureAwait(false);
        }
    }
}
