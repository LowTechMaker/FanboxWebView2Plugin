using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace SceneGallery.Plugin.FanboxWebView2;

internal sealed partial class FanboxWebViewHost : IDisposable
{
    private static readonly TimeSpan IdleShutdownDelay = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan DisposeDrainTimeout = TimeSpan.FromSeconds(10);

    private readonly Action<string> _log;
    private readonly string _userDataFolder;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly object _lifetimeLock = new();

    private Windows.System.DispatcherQueueController? _dqController;
    private Windows.System.DispatcherQueue? _dq;
    private CoreWebView2Environment? _environment;
    private CoreWebView2Controller? _controller;
    private CoreWebView2? _webView;
    private Timer? _idleShutdownTimer;
    private IntPtr _hwnd;
    private int _activeOperations;
    private bool _initialized;
    private bool _disposed;

    internal FanboxWebViewHost(string storageDirectory, Action<string> log)
    {
        _log = log;
        _userDataFolder = Path.Combine(storageDirectory, "fanbox-webview2-profile");
    }

    internal static bool IsAvailable()
    {
        try
        {
            return !string.IsNullOrWhiteSpace(CoreWebView2Environment.GetAvailableBrowserVersionString());
        }
        catch
        {
            return false;
        }
    }

    internal async Task EnsureInitializedAsync()
    {
        if (_initialized) return;
        await _initLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_initialized) return;

            lock (_lifetimeLock)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(FanboxWebView2Client));
            }

            _dqController = Windows.System.DispatcherQueueController.CreateOnDedicatedThread();
            _dq = _dqController.DispatcherQueue;

            await RunOnDispatcherThread(async () =>
            {
                _hwnd = CreateHostWindow();
                if (_hwnd == IntPtr.Zero)
                    throw new InvalidOperationException("Failed to create Fanbox WebView2 host window.");

                var options = new CoreWebView2EnvironmentOptions();
                _environment = await CoreWebView2Environment.CreateWithOptionsAsync(string.Empty, _userDataFolder, options);
                _controller = await _environment.CreateCoreWebView2ControllerAsync(CoreWebView2ControllerWindowReference.CreateFromWindowHandle((ulong)_hwnd));
                _webView = _controller.CoreWebView2;
                _controller.Bounds = new Windows.Foundation.Rect(0, 0, 1000, 720);
                _controller.IsVisible = false;
            }).ConfigureAwait(false);

            lock (_lifetimeLock)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(FanboxWebView2Client));

                _initialized = true;
            }

            _log("Fanbox WebView2 initialized.");
        }
        catch
        {
            try
            {
                lock (_lifetimeLock)
                {
                    ShutdownWebViewCore();
                }
            }
            catch (Exception ex)
            {
                _log($"Fanbox WebView2 initialization rollback failed: {ex.Message}");
            }

            throw;
        }
        finally
        {
            _initLock.Release();
        }
    }

    internal void BeginOperation()
    {
        lock (_lifetimeLock)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(FanboxWebView2Client));

            _activeOperations++;
            _idleShutdownTimer?.Dispose();
            _idleShutdownTimer = null;
        }
    }

    internal void EndOperation()
    {
        lock (_lifetimeLock)
        {
            if (_activeOperations > 0)
                _activeOperations--;

            if (_activeOperations != 0)
                return;

            Monitor.PulseAll(_lifetimeLock);

            if (_initialized && !_disposed)
            {
                _idleShutdownTimer?.Dispose();
                _idleShutdownTimer = new Timer(
                    _ => ShutdownIdleWebView(),
                    null,
                    IdleShutdownDelay,
                    Timeout.InfiniteTimeSpan);
            }
        }
    }

    internal Task RunOnWebViewThread(Func<CoreWebView2, Task> action)
        => RunOnDispatcherThread(() => action(_webView!));

    internal Task<T> RunOnWebViewThread<T>(Func<CoreWebView2, Task<T>> action)
        => RunOnDispatcherThread(() => action(_webView!));

    internal CoreWebView2WebResourceRequest CreateWebResourceGetRequest(string url, string headers)
        => _environment!.CreateWebResourceRequest(url, "GET", null, headers);

    internal Task ShowChallengeWindowAsync(string pageUrl)
        => RunOnDispatcherThread(() =>
        {
            ShowWindow(_hwnd, SW_SHOW);
            SetWindowText(_hwnd, "Fanbox - Complete login or challenge");
            SetWindowPos(_hwnd, IntPtr.Zero, 100, 100, 1020, 780, SWP_NOZORDER);
            _controller!.IsVisible = true;
            _controller.Bounds = new Windows.Foundation.Rect(0, 0, 1000, 720);
            _webView!.Navigate(pageUrl);
            return Task.CompletedTask;
        });

    internal Task HideChallengeWindowAsync()
        => RunOnDispatcherThread(() =>
        {
            _controller!.IsVisible = false;
            ShowWindow(_hwnd, SW_HIDE);
            return Task.CompletedTask;
        });

    internal static string UnwrapScriptResult(string scriptResult)
    {
        var trimmed = scriptResult.Trim();
        if (trimmed.StartsWith('"'))
            return JsonSerializer.Deserialize<string>(trimmed) ?? "{}";

        return trimmed;
    }

    public void Dispose()
        => Dispose(DisposeDrainTimeout);

    internal void Dispose(TimeSpan remainingTime)
    {
        var operationsDrained = false;
        lock (_lifetimeLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            _idleShutdownTimer?.Dispose();
            _idleShutdownTimer = null;

            operationsDrained = WaitForActiveOperationsToDrain(remainingTime);
            if (!operationsDrained)
            {
                _log(
                    $"Fanbox WebView2 disposal timed out after {DisposeDrainTimeout.TotalSeconds:0} seconds " +
                    $"with {_activeOperations} active operation(s); forcing shutdown.");
            }

            ShutdownWebViewCore();
        }

        if (operationsDrained)
            _initLock.Dispose();
    }

    private void ShutdownIdleWebView()
    {
        lock (_lifetimeLock)
        {
            if (_disposed || _activeOperations > 0 || !_initialized)
                return;

            _idleShutdownTimer?.Dispose();
            _idleShutdownTimer = null;
            ShutdownWebViewCore();
            _log("Fanbox WebView2 closed after idle.");
        }
    }

    private Task RunOnDispatcherThread(Func<Task> action)
    {
        var tcs = new TaskCompletionSource();
        if (_dq?.TryEnqueue(async () =>
        {
            try
            {
                await action();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        }) != true)
        {
            tcs.SetException(new ObjectDisposedException(nameof(FanboxWebView2Client)));
        }

        return tcs.Task;
    }

    private Task<T> RunOnDispatcherThread<T>(Func<Task<T>> action)
    {
        var tcs = new TaskCompletionSource<T>();
        if (_dq?.TryEnqueue(async () =>
        {
            try
            {
                tcs.SetResult(await action());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        }) != true)
        {
            tcs.SetException(new ObjectDisposedException(nameof(FanboxWebView2Client)));
        }

        return tcs.Task;
    }

    private bool WaitForActiveOperationsToDrain(TimeSpan timeout)
    {
        Debug.Assert(Monitor.IsEntered(_lifetimeLock));

        if (_activeOperations == 0)
            return true;
        if (timeout <= TimeSpan.Zero)
            return false;

        var stopwatch = Stopwatch.StartNew();
        while (_activeOperations > 0)
        {
            var remaining = timeout - stopwatch.Elapsed;
            if (remaining <= TimeSpan.Zero || !Monitor.Wait(_lifetimeLock, remaining))
                return false;
        }

        return true;
    }

    private void ShutdownWebViewCore()
    {
        if (_dq is not null)
        {
            var tcs = new TaskCompletionSource();
            if (_dq.TryEnqueue(() =>
            {
                _controller?.Close();
                _controller = null;
                _webView = null;
                _environment = null;
                DestroyHostWindow();
                tcs.SetResult();
            }))
            {
                tcs.Task.Wait(TimeSpan.FromSeconds(5));
            }
            else
            {
                _controller?.Close();
                _controller = null;
                _webView = null;
                _environment = null;
                DestroyHostWindow();
            }
        }
        else
        {
            _controller?.Close();
            _controller = null;
            _webView = null;
            _environment = null;
            DestroyHostWindow();
        }

        if (_dqController is not null)
        {
            _dqController.ShutdownQueueAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
            _dqController = null;
        }

        _dq = null;
        _initialized = false;
    }

    private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;
    private const int SW_SHOW = 5;
    private const int SW_HIDE = 0;
    private const uint SWP_NOZORDER = 0x0004;

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr CreateWindowEx(
        uint dwExStyle, string lpClassName, string lpWindowName,
        uint dwStyle, int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [LibraryImport("user32.dll", EntryPoint = "DestroyWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(IntPtr hWnd);

    [LibraryImport("user32.dll", EntryPoint = "ShowWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowTextW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowText(IntPtr hWnd, string text);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowPos")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    private static IntPtr CreateHostWindow()
        => CreateWindowEx(0, "Static", "Fanbox WebView2", 0,
            0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

    private void DestroyHostWindow()
    {
        if (_hwnd == IntPtr.Zero) return;
        DestroyWindow(_hwnd);
        _hwnd = IntPtr.Zero;
    }
}
