using Microsoft.Web.WebView2.Core;
using SceneGallery.PluginCore.WebView;

namespace SceneGallery.Plugin.FanboxWebView2.Tests;

public sealed class FanboxNavigatorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OutboundMethods_AwaitLeaseBeforeBrowserCall_AndReleaseAfterward(bool api)
    {
        var leaseReady = new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new FakeHost();
        var lease = new Lease();
        var navigator = new FanboxNavigator(host, _ => { }, _ => leaseReady.Task);
        Task call = api
            ? navigator.FetchApiViaNavigationAsync("api", "origin", CancellationToken.None)
            : navigator.NavigateAsync("page", CancellationToken.None);
        Assert.Equal(0, host.BrowserCalls);
        leaseReady.SetResult(lease);
        await call;
        Assert.Equal(1, host.BrowserCalls);
        Assert.True(lease.Disposed);
    }

    [Fact]
    public async Task Challenge_UsesLinkedTokenAndHidesWindow_WithoutOutboundLease()
    {
        var host = new FakeHost();
        var acquisitions = 0;
        var navigator = new FanboxNavigator(host, _ => { }, _ => { acquisitions++; return Task.FromResult<IDisposable>(new Lease()); },
            (_, ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; });
        Assert.True(await navigator.ShowBrowserForChallengeAsync("page", CancellationToken.None, ct =>
        {
            Assert.True(ct.CanBeCanceled);
            return Task.FromResult(true);
        }));
        Assert.Equal(0, acquisitions);
        Assert.Equal(1, host.Shows);
        Assert.Equal(1, host.Hides);
    }

    [Fact]
    public async Task Challenge_CallerCancellationPropagatesAndHidesWindow()
    {
        using var caller = new CancellationTokenSource();
        var host = new FakeHost();
        var navigator = new FanboxNavigator(host, _ => { }, delay: (_, ct) => { caller.Cancel(); return Task.FromCanceled(ct); });
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            navigator.ShowBrowserForChallengeAsync("page", caller.Token, _ => Task.FromResult(false)));
        Assert.Equal(caller.Token, exception.CancellationToken);
        Assert.Equal(1, host.Hides);
    }

    private sealed class Lease : IDisposable
    {
        internal bool Disposed;
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeHost : IWebViewPage
    {
        internal int BrowserCalls, Shows, Hides;
        public Task EnsureInitializedAsync() => Task.CompletedTask;
        public Task RunOnWebViewThread(Func<CoreWebView2, Task> action) { BrowserCalls++; return Task.CompletedTask; }
        public Task<T> RunOnWebViewThread<T>(Func<CoreWebView2, Task<T>> action)
        {
            BrowserCalls++;
            object result = typeof(T) == typeof(bool) ? true : new FanboxNavigationResult(true, 200, "application/json", "{}");
            return Task.FromResult((T)result);
        }
        public CoreWebView2WebResourceRequest CreateWebResourceGetRequest(string url, string headers) => throw new NotSupportedException();
        public Task ShowChallengeWindowAsync(string pageUrl) { Shows++; return Task.CompletedTask; }
        public Task HideChallengeWindowAsync() { Hides++; return Task.CompletedTask; }
    }
}
