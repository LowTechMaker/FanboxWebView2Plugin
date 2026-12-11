using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.FanboxWebView2.Tests;

public sealed class FanboxArtworkServiceTests
{
    private static readonly ArtworkFetchOptions Persist = new(PersistLocally: true);
    private static readonly ArtworkFetchOptions Preview = new(PersistLocally: false);

    [Fact]
    public async Task Initialize_AfterDisposeRejectsBeforeWritingSettings()
    {
        using var context = new FakePluginContext();
        await using var plugin = new FanboxPlugin(new FakeMetadataClient());
        await plugin.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => { _ = plugin.InitializeAsync(context, CancellationToken.None); });
        Assert.Empty(Directory.GetFiles(context.StorageDirectory));
        Assert.Empty(context.Registered);
        Assert.Empty(context.Actions);
    }

    [Fact]
    public async Task Initialize_TwiceDoesNotReplaceOwnedResources()
    {
        using var context = new FakePluginContext();
        await using var plugin = new FanboxPlugin(new FakeMetadataClient());
        await plugin.InitializeAsync(context, CancellationToken.None);
        Assert.Throws<InvalidOperationException>(() => { _ = plugin.InitializeAsync(context, CancellationToken.None); });
        // One initialization's worth: artwork, author and account status; author list, cache, sign in, sign out.
        Assert.Equal(3, context.Registered.Count);
        Assert.Equal(4, context.Actions.Count);
    }

    [Fact]
    public async Task SharedFetch_CancelledWaiterDoesNotCancelProducerOrOtherWaiter()
    {
        using var context = new FakePluginContext();
        var fetched = new TaskCompletionSource<FanboxPostData?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken producerToken = default;
        var client = new FakeMetadataClient { Fetch = ct => { producerToken = ct; return fetched.Task; } };
        await using var plugin = new FanboxPlugin(client);
        await plugin.InitializeAsync(context, CancellationToken.None);
        using var caller = new CancellationTokenSource();
        var id = new ArtworkId("fanbox", "actual:123");
        var first = plugin.FetchAsync(id, Persist, caller.Token);
        var second = plugin.FetchAsync(id, Persist, CancellationToken.None);
        await WaitUntilAsync(() => client.PostCalls == 1);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(producerToken.IsCancellationRequested);
        Assert.Equal(1, client.PostCalls);
        fetched.SetResult(new("123", "actual", "Artist", "Title", null, false, []));
        var result = await second;
        Assert.Equal(ArtworkFetchStatus.Found, result.Status);
        Assert.NotNull(result.Info);
    }

    [Fact]
    public async Task FailedFetch_ReportsFailed_RemovesSharedTask_AndCanRetry()
    {
        using var context = new FakePluginContext();
        var client = new FakeMetadataClient { Fetch = _ => Task.FromException<FanboxPostData?>(new IOException("offline")) };
        await using var plugin = new FanboxPlugin(client);
        await plugin.InitializeAsync(context, CancellationToken.None);
        var id = new ArtworkId("fanbox", "actual:123");
        // Failed, never Gone: the plugin cannot tell a deleted post from a fetch that did not work.
        Assert.Equal(ArtworkFetchResult.Failed, await plugin.FetchAsync(id, Persist, CancellationToken.None));
        client.Fetch = null;
        Assert.Equal(ArtworkFetchStatus.Found, (await plugin.FetchAsync(id, Persist, CancellationToken.None)).Status);
        Assert.Equal(2, client.PostCalls);
    }

    [Fact]
    public async Task Dispose_CancelsSharedProducerBeforePersistenceCleanup()
    {
        using var context = new FakePluginContext();
        var client = new FakeMetadataClient { Fetch = async ct => { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return null; } };
        var plugin = new FanboxPlugin(client);
        await plugin.InitializeAsync(context, CancellationToken.None);
        var pending = plugin.FetchAsync(new("fanbox", "actual:123"), Persist, CancellationToken.None);
        await WaitUntilAsync(() => client.PostCalls == 1);
        await plugin.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(ArtworkFetchResult.Failed, await pending);
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => plugin.FetchAsync(new("fanbox", "actual:123"), Persist, CancellationToken.None));
    }

    [Fact]
    public async Task HostStopping_CancelsSharedProducer()
    {
        using var context = new FakePluginContext();
        CancellationToken producerToken = default;
        var client = new FakeMetadataClient
        {
            Fetch = async ct => { producerToken = ct; await Task.Delay(Timeout.InfiniteTimeSpan, ct); return null; },
        };
        await using var plugin = new FanboxPlugin(client);
        await plugin.InitializeAsync(context, CancellationToken.None);
        var pending = plugin.FetchAsync(new("fanbox", "actual:123"), Persist, CancellationToken.None);
        await WaitUntilAsync(() => client.PostCalls == 1);

        context.Stop();

        Assert.Equal(ArtworkFetchResult.Failed, await pending.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(producerToken.IsCancellationRequested);
    }

    [Fact]
    public async Task PreviewThenSave_PersistsActualPostAndAllAliasesWithoutRefetch()
    {
        using var context = new FakePluginContext();
        var client = new FakeMetadataClient();
        var requested = new ArtworkId("fanbox", "requested:999");
        await using (var plugin = new FanboxPlugin(client))
        {
            await plugin.InitializeAsync(context, CancellationToken.None);
            var previewResult = await plugin.FetchAsync(requested, Preview, CancellationToken.None);
            var preview = previewResult.Info;
            Assert.NotNull(preview);
            Assert.False(preview.IsSavedLocally);
            Assert.False(File.Exists(Path.Combine(context.StorageDirectory, "webview2-metadata-cache.json")));
            var savedResult = await plugin.FetchAsync(requested, Persist, CancellationToken.None);
            var saved = savedResult.Info;
            Assert.NotNull(saved);
            Assert.True(saved.IsSavedLocally);
            Assert.Equal(preview.FetchedAt, saved.FetchedAt);
            Assert.Equal(1, client.PostCalls);
        }

        using var reloaded = new FanboxMetadataCache(context.StorageDirectory, _ => { });
        foreach (var alias in new[] { "requested:999", "actual:123", "123" })
        {
            Assert.True(reloaded.TryGetPost(alias, out var entry), $"Missing persisted alias: {alias}");
            Assert.Equal("123", entry.PostId);
            Assert.Equal("actual", entry.CreatorId);
            Assert.Equal("Artist", entry.AuthorName);
            Assert.Equal(["tag"], entry.Tags);
        }
    }

    [Fact]
    public async Task ForeignProviderId_IsReportedAsFailedWithoutAskingTheBrowser()
    {
        using var context = new FakePluginContext();
        var client = new FakeMetadataClient();
        await using var plugin = new FanboxPlugin(client);
        await plugin.InitializeAsync(context, CancellationToken.None);

        Assert.Equal(ArtworkFetchResult.Failed,
            await plugin.FetchAsync(new ArtworkId("pixiv", "123"), Persist, CancellationToken.None));
        Assert.Equal(0, client.PostCalls);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the producer to start.");
            await Task.Delay(5);
        }
    }

    internal sealed class TestDirectory : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "FanboxTests", Guid.NewGuid().ToString("N"));
        internal TestDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
    }

    internal sealed class FakeMetadataClient : IFanboxMetadataClient
    {
        internal int PostCalls;
        internal Func<CancellationToken, Task<FanboxPostData?>>? Fetch { get; set; }
        public Task<FanboxCreatorData?> FetchCreatorAsync(string creatorId, CancellationToken ct)
            => Task.FromResult<FanboxCreatorData?>(null);
        public Task<FanboxPostData?> FetchPostAsync(FanboxPostKey key, IReadOnlyList<string> creators,
            CancellationToken ct, bool retryOnFailure = true)
        {
            Interlocked.Increment(ref PostCalls);
            return Fetch?.Invoke(ct) ?? Task.FromResult<FanboxPostData?>(
                new("123", "actual", "Artist", "Title", "Description", true, ["tag"]));
        }
    }
}
