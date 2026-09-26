namespace SceneGallery.Plugin.FanboxWebView2.Tests;

public sealed class FanboxHostShutdownTests
{
    [Fact]
    public async Task Shutdown_WaitsForDispatcherCloseBeforeQueue_AndRetainsRealCompletion()
    {
        Action? dispatched = null;
        var queueStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        var cleanup = FanboxWebViewShutdown.RunAsync(action => { dispatched = action; return true; },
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
        await Assert.ThrowsAsync<InvalidOperationException>(() => FanboxWebViewShutdown.RunAsync(
            _ => false, () => closeCalls++, () => Task.CompletedTask));
        Assert.Equal(0, closeCalls);
    }

    [Fact]
    public async Task HostCleanup_DeferredCompletion_KeepsPersistenceAlive_AndIsIdempotent()
    {
        var close = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeCalls = 0;
        var persistenceCalls = 0;
        var host = new FanboxWebViewHost(Path.GetTempPath(), _ => { }, () => { closeCalls++; return close.Task; });
        var drain = new FanboxPluginOperationDrain(TimeSpan.Zero, () => { }, host.BeginDispose,
            () => persistenceCalls++, _ => { });
        drain.Dispose();
        drain.Dispose();
        Assert.False(drain.Completion.IsCompleted);
        Assert.Equal(0, persistenceCalls);
        Assert.Throws<ObjectDisposedException>(host.BeginOperation);
        close.SetResult();
        await drain.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, closeCalls);
        Assert.Equal(1, persistenceCalls);
    }

    [Fact]
    public async Task Shutdown_CloseFailure_IsObservedAndQueueStillStops()
    {
        var queueCalls = 0;
        await Assert.ThrowsAsync<IOException>(() => FanboxWebViewShutdown.RunAsync(
            action => { action(); return true; }, () => throw new IOException("close"),
            () => { queueCalls++; return Task.CompletedTask; }));
        Assert.Equal(1, queueCalls);
    }

    [Fact]
    public async Task Dispose_ExhaustedDeadline_DoesNotStartAnotherShutdownWait()
    {
        var close = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new FanboxWebViewHost(Path.GetTempPath(), _ => { }, () => close.Task);
        var disposing = Task.Run(() => host.Dispose(TimeSpan.Zero));
        try
        {
            await disposing.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.False(close.Task.IsCompleted);
        }
        finally
        {
            close.TrySetResult();
            await disposing;
        }
    }

    [Fact]
    public async Task Dispose_RepeatedCall_DoesNotWaitWithFreshBudget()
    {
        var close = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new FanboxWebViewHost(Path.GetTempPath(), _ => { }, () => close.Task);
        host.Dispose(TimeSpan.Zero);

        var repeated = Task.Run(() => host.Dispose(TimeSpan.FromSeconds(10)));
        try
        {
            await repeated.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(close.Task.IsCompleted);
        }
        finally
        {
            close.TrySetResult();
            await repeated;
        }
    }
}
