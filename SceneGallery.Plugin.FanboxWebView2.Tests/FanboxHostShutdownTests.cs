using SceneGallery.PluginCore.WebView;

namespace SceneGallery.Plugin.FanboxWebView2.Tests;

/// <summary>
/// Teardown ordering of the Core browser page as Fanbox depends on it. The page's own lifecycle
/// (initialization lock, idle close, deadline) is Core code; these tests pin the parts Fanbox's
/// shutdown relies on and that are reachable from outside Core.
/// </summary>
public sealed class FanboxHostShutdownTests
{
    [Fact]
    public async Task Shutdown_WaitsForDispatcherCloseBeforeQueue_AndRetainsRealCompletion()
    {
        Action? dispatched = null;
        var queueStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        var cleanup = WebViewShutdown.RunAsync(action => { dispatched = action; return true; },
            () => order.Add("close"), () => { order.Add("queue"); return queueStopped.Task; });
        Assert.Empty(order);
        Assert.False(new DisposalDeadline(TimeSpan.Zero).Wait(cleanup));
        dispatched!();
        await Task.Yield();
        Assert.False(cleanup.IsCompleted);
        queueStopped.SetResult();
        await cleanup;
        Assert.Equal(["close", "queue"], order);
    }

    [Fact]
    public async Task Shutdown_RejectedDispatcher_DoesNotCloseOnCallerThread()
    {
        var closeCalls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => WebViewShutdown.RunAsync(
            _ => false, () => closeCalls++, () => Task.CompletedTask));
        Assert.Equal(0, closeCalls);
    }

    [Fact]
    public async Task Shutdown_CloseFailure_IsObservedAndQueueStillStops()
    {
        var queueCalls = 0;
        await Assert.ThrowsAsync<IOException>(() => WebViewShutdown.RunAsync(
            action => { action(); return true; }, () => throw new IOException("close"),
            () => { queueCalls++; return Task.CompletedTask; }));
        Assert.Equal(1, queueCalls);
    }

    [Fact]
    public async Task PluginDrain_DisposesClientThenReleasesLeaseThenPersistence()
    {
        // The browser process must be gone before the host may move or delete the profile, and
        // persistence is released only after both: one ordered chain, as FanboxPlugin wires it.
        using var directory = new FakePluginContext();
        var lease = new FakePluginContext.FakeLease(Path.Combine(directory.StorageDirectory, "profile"));
        var client = new FanboxWebView2Client(
            new WebViewPage(lease.UserDataFolder, "Fanbox", "Fanbox", _ => { }), lease,
            new RateLimiter(TimeSpan.Zero), _ => { });
        var persistenceCalls = 0;
        var leaseDisposedAtPersistence = -1;
        var drain = new PluginOperationDrain(nameof(FanboxPlugin), TimeSpan.Zero, () => { }, client.BeginDispose,
            () => { persistenceCalls++; leaseDisposedAtPersistence = lease.DisposeCount; }, _ => { });

        drain.Dispose();
        drain.Dispose();

        await drain.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, persistenceCalls);
        Assert.Equal(1, leaseDisposedAtPersistence);
        Assert.Equal(1, lease.DisposeCount);
    }
}
