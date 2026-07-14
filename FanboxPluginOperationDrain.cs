using System.Diagnostics;

namespace SceneGallery.Plugin.FanboxWebView2;

internal sealed class FanboxPluginOperationDrain : IDisposable
{
    private readonly object _gate = new();
    private readonly TimeSpan _disposeTimeout;
    private readonly Action<TimeSpan> _disposeHost;
    private readonly Action _disposeCache;
    private readonly Action<int> _logTimeout;

    private int _activeProducers;
    private bool _disposing;
    private bool _hostDisposeCompleted;
    private bool _cacheDisposeDeferred;
    private bool _cacheDisposed;

    internal FanboxPluginOperationDrain(
        TimeSpan disposeTimeout,
        Action<TimeSpan> disposeHost,
        Action disposeCache,
        Action<int> logTimeout)
    {
        _disposeTimeout = disposeTimeout;
        _disposeHost = disposeHost;
        _disposeCache = disposeCache;
        _logTimeout = logTimeout;
    }

    internal bool IsDisposing
    {
        get
        {
            lock (_gate)
                return _disposing;
        }
    }

    internal async Task<T> RunProducerAsync<T>(Func<Task<T>> producer)
    {
        BeginProducer();
        try
        {
            return await producer().ConfigureAwait(false);
        }
        finally
        {
            EndProducer();
        }
    }

    public void Dispose()
    {
        var stopwatch = Stopwatch.StartNew();
        var timedOutProducerCount = 0;
        lock (_gate)
        {
            if (_disposing)
                return;

            _disposing = true;
            while (_activeProducers > 0)
            {
                var remaining = _disposeTimeout - stopwatch.Elapsed;
                if (remaining <= TimeSpan.Zero || !Monitor.Wait(_gate, remaining))
                    break;
            }

            if (_activeProducers > 0)
            {
                _cacheDisposeDeferred = true;
                timedOutProducerCount = _activeProducers;
            }
        }

        if (timedOutProducerCount > 0)
            _logTimeout(timedOutProducerCount);

        var hostRemaining = timedOutProducerCount > 0
            ? TimeSpan.Zero
            : _disposeTimeout - stopwatch.Elapsed;
        if (hostRemaining < TimeSpan.Zero)
            hostRemaining = TimeSpan.Zero;

        try
        {
            _disposeHost(hostRemaining);
        }
        finally
        {
            CompleteHostDispose();
        }
    }

    private void BeginProducer()
    {
        lock (_gate)
        {
            if (_disposing)
                throw new ObjectDisposedException(nameof(FanboxPlugin));

            _activeProducers++;
        }
    }

    private void EndProducer()
    {
        Action? disposeCache = null;
        lock (_gate)
        {
            Debug.Assert(_activeProducers > 0);
            _activeProducers--;
            if (_activeProducers != 0)
                return;

            Monitor.PulseAll(_gate);
            if (_disposing && _hostDisposeCompleted && _cacheDisposeDeferred && !_cacheDisposed)
            {
                _cacheDisposed = true;
                disposeCache = _disposeCache;
            }
        }

        disposeCache?.Invoke();
    }

    private void CompleteHostDispose()
    {
        Action? disposeCache = null;
        lock (_gate)
        {
            _hostDisposeCompleted = true;
            if (_activeProducers == 0 && !_cacheDisposed)
            {
                _cacheDisposed = true;
                disposeCache = _disposeCache;
            }
            else if (_activeProducers > 0)
            {
                _cacheDisposeDeferred = true;
            }
        }

        disposeCache?.Invoke();
    }
}
