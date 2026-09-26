namespace SceneGallery.Plugin.FanboxWebView2.Tests;

public sealed class FanboxApiClientTests
{
    [Fact]
    public async Task Post_CandidatesAreOrderedAndDistinct_AndNoDataRetryCanBeDisabled()
    {
        var navigation = new Navigation();
        var began = 0;
        var ended = 0;
        var client = Create(navigation, () => began++, () => ended++);
        Assert.Null(await client.FetchPostAsync(new("known", "123"), ["KNOWN", "second", "Second"], CancellationToken.None, false));
        Assert.Equal(["https://known.fanbox.cc/posts/123", "https://second.fanbox.cc/posts/123"], navigation.Pages);
        Assert.Equal(1, began);
        Assert.Equal(1, ended);
    }

    [Fact]
    public async Task Post_ExceptionRetryPolicy_PreservesFiveAndTwentySecondDelays()
    {
        var navigation = new Navigation { Error = new IOException("offline") };
        var delays = new List<TimeSpan>();
        var ended = 0;
        var client = Create(navigation, () => { }, () => ended++, (delay, _) => { delays.Add(delay); return Task.CompletedTask; });
        await Assert.ThrowsAsync<IOException>(() => client.FetchPostAsync(new("known", "123"), [], CancellationToken.None, false));
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20)], delays);
        Assert.Equal(3, navigation.Pages.Count);
        Assert.Equal(1, ended);
    }

    [Fact]
    public async Task Post_CancellationEndsOperationWithoutRetry()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var ended = 0;
        var navigation = new Navigation();
        var client = Create(navigation, () => { }, () => ended++);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.FetchPostAsync(new("known", "123"), [], cancelled.Token));
        Assert.Empty(navigation.Pages);
        Assert.Equal(1, ended);
    }

    private static FanboxApiClient Create(Navigation navigation, Action begin, Action end,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
        => new(navigation, new RateLimiter(TimeSpan.Zero), _ => { }, begin, end,
            (_, _) => Task.FromResult(new FanboxNavigationResult(true, 200, "application/json", "{}")), delay);

    private sealed class Navigation : IFanboxNavigator
    {
        internal readonly List<string> Pages = [];
        internal Exception? Error { get; set; }
        public Task<bool> NavigateAsync(string url, CancellationToken ct) => Task.FromResult(true);
        public Task<string?> FetchPostPageSnapshotJsonAsync(string url, CancellationToken ct)
        { Pages.Add(url); return Error is null ? Task.FromResult<string?>(null) : Task.FromException<string?>(Error); }
        public Task<FanboxNavigationResult> FetchApiViaNavigationAsync(string apiUrl, string originUrl, CancellationToken ct)
            => Task.FromResult(new FanboxNavigationResult(true, 200, "application/json", "{}"));
        public Task<bool> ShowBrowserForChallengeAsync(string url, CancellationToken ct, Func<CancellationToken, Task<bool>> probe)
            => probe(ct);
    }
}
