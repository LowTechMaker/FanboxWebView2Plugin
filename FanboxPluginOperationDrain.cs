namespace SceneGallery.Plugin.FanboxWebView2;

/// <summary>Fanbox policy wrapper; the shared primitive owns admission, the deadline and deferred persistence.</summary>
internal sealed class FanboxPluginOperationDrain : IDisposable
{
    private readonly PluginOperationDrain _inner;

    internal FanboxPluginOperationDrain(TimeSpan timeout, Action cancel, Action<TimeSpan> disposeHost,
        Action disposeCache, Action<int> logTimeout)
        : this(timeout, cancel, deadline => { disposeHost(deadline.Remaining); return Task.CompletedTask; },
            disposeCache, logTimeout) { }

    internal FanboxPluginOperationDrain(TimeSpan timeout, Action cancel, Func<DisposalDeadline, Task> disposeHost,
        Action disposeCache, Action<int> logTimeout, Action<Exception>? logFailure = null)
        => _inner = new PluginOperationDrain(nameof(FanboxPlugin), timeout, cancel, disposeHost,
            disposeCache, logTimeout, logFailure);

    internal bool IsDisposing => _inner.IsDisposing;
    internal Task Completion => _inner.Completion;
    internal Task<T> RunProducerAsync<T>(Func<Task<T>> producer) => _inner.RunProducerAsync(producer);
    public void Dispose() => _inner.Dispose();
}
