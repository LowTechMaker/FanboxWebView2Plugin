using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.FanboxWebView2.Tests;

public sealed class FanboxArtworkServiceTests
{
    [Fact]
    public void Initialize_AfterDisposeRejectsBeforeWritingSettings()
    {
        using var directory = new TestDirectory();
        using var plugin = new FanboxPlugin(new FakeMetadataClient());
        plugin.Dispose();
        Assert.Throws<ObjectDisposedException>(() => plugin.Initialize(new TestHost(directory.Path)));
        Assert.Empty(Directory.GetFiles(directory.Path));
    }

    [Fact]
    public void Initialize_TwiceDoesNotReplaceOwnedResources()
    {
        using var directory = new TestDirectory();
        using var plugin = new FanboxPlugin(new FakeMetadataClient());
        var host = new TestHost(directory.Path);
        plugin.Initialize(host);
        Assert.Throws<InvalidOperationException>(() => plugin.Initialize(host));
    }

    [Fact]
    public async Task SharedFetch_CancelledWaiterDoesNotCancelProducerOrOtherWaiter()
    {
        using var directory = new TestDirectory();
        var fetched = new TaskCompletionSource<FanboxPostData?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken producerToken = default;
        var client = new FakeMetadataClient { Fetch = ct => { producerToken = ct; return fetched.Task; } };
        using var plugin = new FanboxPlugin(client);
        plugin.Initialize(new TestHost(directory.Path));
        using var caller = new CancellationTokenSource();
        var id = new ArtworkId("fanbox", "actual:123");
        var first = plugin.FetchArtworkInfoAsync(id, caller.Token);
        var second = plugin.FetchArtworkInfoAsync(id, CancellationToken.None);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(producerToken.IsCancellationRequested);
        Assert.Equal(1, client.PostCalls);
        fetched.SetResult(new("123", "actual", "Artist", "Title", null, false, []));
        Assert.NotNull(await second);
    }

    [Fact]
    public async Task FailedFetch_RemovesSharedTask_AndCanRetry()
    {
        using var directory = new TestDirectory();
        var client = new FakeMetadataClient { Fetch = _ => Task.FromException<FanboxPostData?>(new IOException("offline")) };
        using var plugin = new FanboxPlugin(client);
        plugin.Initialize(new TestHost(directory.Path));
        var id = new ArtworkId("fanbox", "actual:123");
        Assert.Null(await plugin.FetchArtworkInfoAsync(id, CancellationToken.None));
        client.Fetch = null;
        Assert.NotNull(await plugin.FetchArtworkInfoAsync(id, CancellationToken.None));
        Assert.Equal(2, client.PostCalls);
    }

    [Fact]
    public async Task Dispose_CancelsSharedProducerBeforePersistenceCleanup()
    {
        using var directory = new TestDirectory();
        var client = new FakeMetadataClient { Fetch = async ct => { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return null; } };
        var plugin = new FanboxPlugin(client);
        plugin.Initialize(new TestHost(directory.Path));
        var pending = plugin.FetchArtworkInfoAsync(new("fanbox", "actual:123"), CancellationToken.None);
        await Task.Run(plugin.Dispose).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Null(await pending);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => plugin.FetchArtworkInfoAsync(new("fanbox", "actual:123"), CancellationToken.None));
    }

    [Fact]
    public async Task PreviewThenSave_PersistsActualPostAndAllAliasesWithoutRefetch()
    {
        using var directory = new TestDirectory();
        var client = new FakeMetadataClient();
        var requested = new ArtworkId("fanbox", "requested:999");
        using (var plugin = new FanboxPlugin(client))
        {
            plugin.Initialize(new TestHost(directory.Path));
            var preview = await plugin.FetchArtworkInfoAsync(requested, CancellationToken.None, false);
            Assert.NotNull(preview);
            Assert.False(preview.IsSavedLocally);
            Assert.False(File.Exists(System.IO.Path.Combine(directory.Path, "webview2-metadata-cache.json")));
            var saved = await plugin.FetchArtworkInfoAsync(requested, CancellationToken.None);
            Assert.NotNull(saved);
            Assert.True(saved.IsSavedLocally);
            Assert.Equal(preview.FetchedAt, saved.FetchedAt);
            Assert.Equal(1, client.PostCalls);
        }

        using var reloaded = new FanboxMetadataCache(directory.Path, _ => { });
        foreach (var alias in new[] { "requested:999", "actual:123", "123" })
        {
            Assert.True(reloaded.TryGetPost(alias, out var entry), $"Missing persisted alias: {alias}");
            Assert.Equal("123", entry.PostId);
            Assert.Equal("actual", entry.CreatorId);
            Assert.Equal("Artist", entry.AuthorName);
            Assert.Equal(["tag"], entry.Tags);
        }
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

    internal sealed class TestHost(string path) : IPluginHost
    {
        public string StorageDirectory => path;
        public void Log(string message) { }
    }

    internal sealed class TestDirectory : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "FanboxTests", Guid.NewGuid().ToString("N"));
        internal TestDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, true);
    }
}
