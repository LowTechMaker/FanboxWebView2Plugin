using System.Text.Json;

namespace SceneGallery.Plugin.FanboxWebView2.Tests;

public sealed class FanboxPluginOperationDrainTests
{
    [Fact]
    public async Task PluginFetchArtworkInfo_AfterDispose_RejectsNewProducer()
    {
        using var plugin = new FanboxPlugin();
        plugin.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => plugin.FetchArtworkInfoAsync(
            new SceneGallery.PluginSdk.ArtworkId(plugin.ProviderId, "123"),
            CancellationToken.None));
    }

    [Fact]
    public async Task Dispose_AfterProducerDrains_DisposesHostThenFlushesCache()
    {
        using var directory = new CacheTempDirectory();
        var order = new List<string>();
        var cache = new FanboxMetadataCache(directory.Path, _ => { });
        cache.SetPost(
            new FanboxPostKey("requested", "999"),
            new FanboxMetadataCache.PostEntry(
                "123",
                "creator",
                "Artist",
                "Title",
                null,
                false,
                [],
                DateTimeOffset.UtcNow));
        var drain = new FanboxPluginOperationDrain(
            TimeSpan.FromSeconds(2),
            () => { },
            remaining =>
            {
                Assert.True(remaining > TimeSpan.Zero);
                order.Add("host");
            },
            () =>
            {
                cache.Dispose();
                order.Add("cache");
            },
            _ => { });
        var started = NewSignal();
        var release = NewSignal();
        var producer = drain.RunProducerAsync(async () =>
        {
            started.SetResult();
            await release.Task;
            return 42;
        });
        await started.Task;

        var disposing = Task.Run(drain.Dispose);
        Assert.True(SpinWait.SpinUntil(() => drain.IsDisposing, TimeSpan.FromSeconds(1)));
        release.SetResult();

        Assert.Equal(42, await producer);
        await disposing.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(["host", "cache"], order);
        var persisted = JsonSerializer.Deserialize<Dictionary<string, FanboxMetadataCache.PostEntry>>(
            File.ReadAllText(Path.Combine(directory.Path, "webview2-metadata-cache.json")))!;
        Assert.Equal("Artist", persisted["123"].AuthorName);
    }

    [Fact]
    public async Task RunProducerAsync_AfterDispose_RejectsNewProducer()
    {
        var producerInvoked = false;
        var drain = new FanboxPluginOperationDrain(
            TimeSpan.FromSeconds(1),
            () => { },
            _ => { },
            () => { },
            _ => { });
        drain.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => drain.RunProducerAsync(async () =>
        {
            producerInvoked = true;
            await Task.Yield();
            return 1;
        }));
        Assert.False(producerInvoked);
    }

    [Fact]
    public async Task Dispose_WhenDeadlineIsExhausted_ForcesHostWithoutDeadlock()
    {
        TimeSpan? hostRemaining = null;
        var cacheDisposeCount = 0;
        var timedOutProducerCount = 0;
        var drain = new FanboxPluginOperationDrain(
            TimeSpan.FromMilliseconds(50),
            () => { },
            remaining => hostRemaining = remaining,
            () => Interlocked.Increment(ref cacheDisposeCount),
            count => timedOutProducerCount = count);
        var started = NewSignal();
        var release = NewSignal();
        var producer = drain.RunProducerAsync(async () =>
        {
            started.SetResult();
            await release.Task;
            return 1;
        });
        await started.Task;

        await Task.Run(drain.Dispose).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(TimeSpan.Zero, hostRemaining);
        Assert.Equal(1, timedOutProducerCount);
        Assert.Equal(0, Volatile.Read(ref cacheDisposeCount));
        release.SetResult();
        Assert.Equal(1, await producer);
        Assert.Equal(1, Volatile.Read(ref cacheDisposeCount));
    }

    [Fact]
    public async Task DeferredCacheDispose_RunsAfterLastProducerEnds()
    {
        var order = new List<string>();
        var cacheDisposeCount = 0;
        var drain = new FanboxPluginOperationDrain(
            TimeSpan.FromMilliseconds(50),
            () => { },
            _ => order.Add("host"),
            () =>
            {
                Interlocked.Increment(ref cacheDisposeCount);
                order.Add("cache");
            },
            _ => { });
        var firstStarted = NewSignal();
        var secondStarted = NewSignal();
        var releaseFirst = NewSignal();
        var releaseSecond = NewSignal();
        var first = drain.RunProducerAsync(async () =>
        {
            firstStarted.SetResult();
            await releaseFirst.Task;
            return 1;
        });
        var second = drain.RunProducerAsync(async () =>
        {
            secondStarted.SetResult();
            await releaseSecond.Task;
            return 2;
        });
        await Task.WhenAll(firstStarted.Task, secondStarted.Task);

        await Task.Run(drain.Dispose).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(["host"], order);
        Assert.Equal(0, Volatile.Read(ref cacheDisposeCount));

        releaseFirst.SetResult();
        Assert.Equal(1, await first);
        Assert.Equal(0, Volatile.Read(ref cacheDisposeCount));

        releaseSecond.SetResult();
        Assert.Equal(2, await second);
        Assert.Equal(1, Volatile.Read(ref cacheDisposeCount));
        Assert.Equal(["host", "cache"], order);
    }

    [Fact]
    public async Task Dispose_CancelsActiveOperationsBeforeWaitingForProducer()
    {
        using var shutdownCts = new CancellationTokenSource();
        var order = new List<string>();
        var drain = new FanboxPluginOperationDrain(
            TimeSpan.FromSeconds(2),
            () =>
            {
                order.Add("cancel");
                shutdownCts.Cancel();
            },
            _ => order.Add("host"),
            () => order.Add("cache"),
            _ => { });
        var started = NewSignal();
        var producer = drain.RunProducerAsync(async () =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, shutdownCts.Token);
            return 1;
        });
        await started.Task;

        await Task.Run(drain.Dispose).WaitAsync(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => producer);
        Assert.Equal(["cancel", "host", "cache"], order);
    }

    private static TaskCompletionSource NewSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class CacheTempDirectory : IDisposable
    {
        internal CacheTempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "SceneGallery.Plugin.FanboxWebView2.Tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        internal string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // Best-effort cleanup for a test-only temporary directory.
            }
        }
    }
}
