using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace SceneGallery.Plugin.FanboxWebView2;

internal sealed partial class FanboxWebView2Client : IDisposable
{
    private sealed record FetchResult(bool Ok, int Status, string? ContentType, string? Body);
    private sealed record ApiDocument(string? Href, string? ContentType, string? Text);

    private static readonly TimeSpan NavigationTimeout = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan ChallengeTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan IdleShutdownDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DisposeDrainTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20)];

    private readonly RateLimiter _rateLimiter;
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

    public FanboxWebView2Client(string storageDirectory, RateLimiter rateLimiter, Action<string> log)
    {
        _rateLimiter = rateLimiter;
        _log = log;
        _userDataFolder = Path.Combine(storageDirectory, "fanbox-webview2-profile");
    }

    public static bool IsAvailable()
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

    public async Task<FanboxCreatorData?> FetchCreatorAsync(string creatorId, CancellationToken ct)
    {
        BeginOperation();
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                using var lease = await _rateLimiter.AcquireAsync(ct).ConfigureAwait(false);

                try
                {
                    var json = await FetchJsonFromCreatorOriginAsync(
                        creatorId,
                        $"https://api.fanbox.cc/creator.get?creatorId={Uri.EscapeDataString(creatorId)}",
                        ct).ConfigureAwait(false);

                    if (json is not null)
                        return FanboxApiModels.ParseCreator(json, creatorId);

                    if (attempt < RetryDelays.Length)
                    {
                        _log($"Fanbox WebView2 creator fetch returned no data for {creatorId}, retrying in {RetryDelays[attempt].TotalSeconds}s");
                        await Task.Delay(RetryDelays[attempt], ct).ConfigureAwait(false);
                        continue;
                    }

                    return null;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (attempt < RetryDelays.Length)
                {
                    _log($"Fanbox WebView2 creator fetch failed for {creatorId}: {ex.Message}, retrying in {RetryDelays[attempt].TotalSeconds}s");
                    await Task.Delay(RetryDelays[attempt], ct).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    throw;
                }
            }
        }
        finally
        {
            EndOperation();
        }
    }

    public async Task<FanboxPostData?> FetchPostAsync(
        FanboxPostKey key,
        IReadOnlyList<string> creatorCandidates,
        CancellationToken ct,
        bool retryOnFailure = true)
    {
        BeginOperation();
        try
        {
            var creators = BuildCreatorCandidates(key, creatorCandidates);
            if (creators.Count == 0)
            {
                _log($"Fanbox WebView2 cannot fetch post {key.PostId}: no creator id is known. Add creator URLs in plugin settings.");
                return null;
            }

            for (var attempt = 0; ; attempt++)
            {
                using var lease = await _rateLimiter.AcquireAsync(ct).ConfigureAwait(false);

                try
                {
                    foreach (var creatorId in creators)
                    {
                        var data = await FetchPostPageAsync(creatorId, key, ct).ConfigureAwait(false);
                        if (data is not null)
                            return data;
                    }

                    if (retryOnFailure && attempt < RetryDelays.Length)
                    {
                        _log($"Fanbox WebView2 post fetch returned no data for {key.PostId}, retrying in {RetryDelays[attempt].TotalSeconds}s");
                        await Task.Delay(RetryDelays[attempt], ct).ConfigureAwait(false);
                        continue;
                    }

                    return null;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (attempt < RetryDelays.Length)
                {
                    _log($"Fanbox WebView2 post fetch failed for {key.PostId}: {ex.Message}, retrying in {RetryDelays[attempt].TotalSeconds}s");
                    await Task.Delay(RetryDelays[attempt], ct).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    throw;
                }
            }
        }
        finally
        {
            EndOperation();
        }
    }

    private static IReadOnlyList<string> BuildCreatorCandidates(
        FanboxPostKey key,
        IReadOnlyList<string> settingsCandidates)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(key.CreatorId) && seen.Add(key.CreatorId))
            result.Add(key.CreatorId);

        foreach (var candidate in settingsCandidates)
            if (seen.Add(candidate))
                result.Add(candidate);

        return result;
    }

    private async Task<FanboxPostData?> FetchPostPageAsync(
        string creatorId,
        FanboxPostKey key,
        CancellationToken ct)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);

        var postId = key.PostId;
        var postUrl = $"https://{creatorId}.fanbox.cc/posts/{Uri.EscapeDataString(postId)}";
        var navigated = await RunOnWebViewThread(() => NavigateAndWaitAsync(postUrl, ct)).ConfigureAwait(false);
        if (!navigated)
        {
            _log($"Fanbox WebView2 could not navigate to {postUrl}");
            return null;
        }

        var dismissed = await RunOnWebViewThread(() => DismissAgeGateIfPresentAsync()).ConfigureAwait(false);
        if (dismissed)
            await Task.Delay(1500, ct).ConfigureAwait(false);

        var snapshot = await RunOnWebViewThread(() => ReadPostPageAsync()).ConfigureAwait(false);
        var parseResult = FanboxPageParser.ParsePost(snapshot, postId);
        if (parseResult.Failure == FanboxPageParseFailure.NotFound)
        {
            _log($"Fanbox WebView2 post page was 404 for {postUrl}");
            return null;
        }
        if (parseResult.Failure == FanboxPageParseFailure.MissingCreator)
        {
            _log($"Fanbox WebView2 post page did not expose creator id for {postUrl}: title={FanboxPageParser.SelectMetaTitle(snapshot) ?? ""}; canonical={snapshot.CanonicalUrl ?? ""}; ogUrl={snapshot.OpenGraphUrl ?? ""}");
            return null;
        }
        if (parseResult.Failure == FanboxPageParseFailure.MissingMetadata)
        {
            _log($"Fanbox WebView2 post page did not expose metadata for {postUrl}: {Truncate(snapshot.Text ?? string.Empty, 500)}");
            return null;
        }

        return parseResult.Data;
    }

    private async Task<bool> DismissAgeGateIfPresentAsync()
    {
        var script = """
            (() => {
              const modal = document.querySelector('[class*="ConfirmAdultContentModal"]');
              if (!modal) return false;
              const btns = modal.querySelectorAll('button');
              for (const btn of btns) {
                const t = btn.textContent.trim();
                if (t === '是' || t === 'Yes' || t === 'はい' || t === '表示する') {
                  btn.click();
                  return true;
                }
              }
              return false;
            })();
            """;
        var result = await _webView!.ExecuteScriptAsync(script);
        return result.Trim() == "true";
    }

    private async Task<FanboxPageSnapshot> ReadPostPageAsync()
    {
        var script = """
            (() => JSON.stringify({
              href: String(location && location.href ? location.href : ""),
              canonicalUrl: String(document.querySelector('link[rel="canonical"]')?.href || ""),
              openGraphUrl: String(document.querySelector('meta[property="og:url"]')?.content || ""),
              openGraphTitle: String(document.querySelector('meta[property="og:title"]')?.content || ""),
              twitterTitle: String(document.querySelector('meta[name="twitter:title"]')?.content || ""),
              documentTitle: String(document.title || ""),
              openGraphDescription: String(document.querySelector('meta[property="og:description"]')?.content || ""),
              metaDescription: String(document.querySelector('meta[name="description"]')?.content || ""),
              keywords: String(document.querySelector('meta[name="keywords"]')?.content || ""),
              hydrationJson: String(document.getElementById('__NEXT_DATA__')?.textContent || ""),
              text: String(document && document.body ? document.body.innerText : "")
            }))();
            """;
        var scriptResult = await _webView!.ExecuteScriptAsync(script);
        var resultJson = UnwrapScriptResult(scriptResult);
        return FanboxPageParser.DeserializeSnapshot(resultJson);
    }

    private async Task<string?> FetchJsonFromCreatorOriginAsync(
        string creatorId,
        string apiUrl,
        CancellationToken ct)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);

        var originUrl = $"https://{creatorId}.fanbox.cc/";
        var navigated = await RunOnWebViewThread(() => NavigateAndWaitAsync(originUrl, ct)).ConfigureAwait(false);
        if (!navigated)
        {
            _log($"Fanbox WebView2 could not navigate to {originUrl}");
            return null;
        }

        var result = await RunOnWebViewThread(() => FetchApiViaNavigationAsync(apiUrl, originUrl, ct)).ConfigureAwait(false);
        if (IsJsonSuccess(result))
            return result.Body!;

        _log($"Fanbox WebView2 fetch returned {result.Status} ({result.ContentType ?? "no content type"}) from {creatorId}: {Truncate(BodyOrEmpty(result), 500)}");

        if (ShouldShowChallenge(result))
        {
            var completed = await ShowBrowserForChallengeAsync(originUrl, apiUrl, ct).ConfigureAwait(false);
            if (!completed)
                return null;

            result = await RunOnWebViewThread(() => FetchApiViaNavigationAsync(apiUrl, originUrl, ct)).ConfigureAwait(false);
            if (IsJsonSuccess(result))
                return result.Body!;

            _log($"Fanbox WebView2 fetch still returned {result.Status} after browser setup for {creatorId}: {Truncate(BodyOrEmpty(result), 500)}");
        }

        return null;
    }

    private static string Truncate(string text, int maxLength)
    {
        text = text.ReplaceLineEndings(" ").Trim();
        return text.Length <= maxLength ? text : text[..maxLength] + " ... <truncated>";
    }

    private static bool IsJsonSuccess(FetchResult result)
        => result.Ok
           && result.ContentType?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true
           && result.Body?.TrimStart().StartsWith('{') == true;

    private static bool ShouldShowChallenge(FetchResult result)
        => result.Status is 401 or 403
           || result.ContentType?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true
           || BodyOrEmpty(result).Contains("hcaptcha", StringComparison.OrdinalIgnoreCase)
           || BodyOrEmpty(result).Contains("challenge", StringComparison.OrdinalIgnoreCase);

    private static string BodyOrEmpty(FetchResult result)
        => result.Body ?? string.Empty;

    private async Task EnsureInitializedAsync()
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

            await RunOnWebViewThread(async () =>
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

    private void BeginOperation()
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

    private void EndOperation()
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

    private Task RunOnWebViewThread(Func<Task> action)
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

    private Task<T> RunOnWebViewThread<T>(Func<Task<T>> action)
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

    private async Task<bool> NavigateAndWaitAsync(string url, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>();
        using var cancelReg = ct.Register(() => tcs.TrySetCanceled(ct));
        using var timeout = new CancellationTokenSource(NavigationTimeout);
        using var timeoutReg = timeout.Token.Register(() => tcs.TrySetResult(false));

        void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
            => tcs.TrySetResult(args.IsSuccess);

        _webView!.NavigationCompleted += OnNavigationCompleted;
        try
        {
            _webView.Navigate(url);
            return await tcs.Task;
        }
        finally
        {
            _webView.NavigationCompleted -= OnNavigationCompleted;
        }
    }

    private async Task<FetchResult> FetchApiAsync(string apiUrl, CancellationToken ct)
    {
        var apiUrlLiteral = JsonSerializer.Serialize(apiUrl);
        var script = $$"""
            (async () => {
              try {
                const response = await fetch({{apiUrlLiteral}}, {
                  credentials: "include",
                  headers: { "accept": "application/json, text/plain, */*" }
                });
                const body = await response.text();
                return JSON.stringify({
                  ok: response.ok,
                  status: response.status,
                  contentType: response.headers.get("content-type"),
                  body
                });
              } catch (error) {
                const details = {
                  name: String(error && error.name ? error.name : ""),
                  message: String(error && error.message ? error.message : ""),
                  stack: String(error && error.stack ? error.stack : ""),
                  href: String(location && location.href ? location.href : ""),
                  origin: String(location && location.origin ? location.origin : ""),
                  readyState: String(document && document.readyState ? document.readyState : "")
                };
                return JSON.stringify({
                  ok: false,
                  status: 0,
                  contentType: null,
                  body: JSON.stringify(details)
                });
              }
            })();
            """;

        var scriptTask = _webView!.ExecuteScriptAsync(script).AsTask();
        string scriptResult;
        try
        {
            scriptResult = await scriptTask.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ObserveAbandonedScript(scriptTask, apiUrl);
            throw;
        }

        var resultJson = UnwrapScriptResult(scriptResult);
        return JsonSerializer.Deserialize<FetchResult>(resultJson, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
        }) ?? new FetchResult(false, 0, null, "No result");
    }

    private void ObserveAbandonedScript(Task scriptTask, string apiUrl)
    {
        _ = scriptTask.ContinueWith(
            completed =>
            {
                var error = completed.Exception!.GetBaseException();
                _log($"Fanbox WebView2 API script failed after its caller stopped waiting for {apiUrl}: {error.Message}");
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task<FetchResult> FetchApiViaNavigationAsync(
        string apiUrl,
        string originUrl,
        CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs>();
        using var cancelReg = ct.Register(() => tcs.TrySetCanceled(ct));

        void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
            => tcs.TrySetResult(args);

        _webView!.NavigationCompleted += OnNavigationCompleted;
        try
        {
            var origin = originUrl.TrimEnd('/');
            var headers = string.Join("\r\n", [
                "Accept: application/json, text/plain, */*",
                $"Origin: {origin}",
                $"Referer: {origin}/"
            ]);
            var request = _environment!.CreateWebResourceRequest(apiUrl, "GET", null, headers);
            _webView.NavigateWithWebResourceRequest(request);
            CoreWebView2NavigationCompletedEventArgs args;
            try
            {
                args = await tcs.Task.WaitAsync(NavigationTimeout, ct);
            }
            catch (TimeoutException)
            {
                return new FetchResult(
                    false,
                    0,
                    null,
                    $"Navigation timed out after {NavigationTimeout.TotalSeconds:0} seconds.");
            }

            if (!args.IsSuccess)
                return new FetchResult(false, 0, null, $"Navigation failed: {args.WebErrorStatus}");

            var document = await ReadCurrentDocumentAsync();
            var status = args.HttpStatusCode;
            var ok = status is >= 200 and < 300;
            return new FetchResult(ok, status, document.ContentType, document.Text ?? "");
        }
        finally
        {
            _webView.NavigationCompleted -= OnNavigationCompleted;
        }
    }

    private async Task<ApiDocument> ReadCurrentDocumentAsync()
    {
        var script = """
            (() => JSON.stringify({
              href: String(location && location.href ? location.href : ""),
              contentType: String(document && document.contentType ? document.contentType : ""),
              text: String(document && document.body ? document.body.innerText : "")
            }))();
            """;
        var scriptResult = await _webView!.ExecuteScriptAsync(script);
        var resultJson = UnwrapScriptResult(scriptResult);
        return JsonSerializer.Deserialize<ApiDocument>(resultJson, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
        }) ?? new ApiDocument(null, null, null);
    }

    private static string UnwrapScriptResult(string scriptResult)
    {
        var trimmed = scriptResult.Trim();
        if (trimmed.StartsWith('"'))
            return JsonSerializer.Deserialize<string>(trimmed) ?? "{}";

        return trimmed;
    }

    private async Task<bool> ShowBrowserForChallengeAsync(string pageUrl, string apiUrl, CancellationToken ct)
    {
        await RunOnWebViewThread(() =>
        {
            ShowWindow(_hwnd, SW_SHOW);
            SetWindowText(_hwnd, "Fanbox - Complete login or challenge");
            SetWindowPos(_hwnd, IntPtr.Zero, 100, 100, 1020, 780, SWP_NOZORDER);
            _controller!.IsVisible = true;
            _controller.Bounds = new Windows.Foundation.Rect(0, 0, 1000, 720);
            _webView!.Navigate(pageUrl);
            return Task.CompletedTask;
        }).ConfigureAwait(false);

        using var timeout = new CancellationTokenSource(ChallengeTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        try
        {
            while (!linked.Token.IsCancellationRequested)
            {
                await Task.Delay(2000, linked.Token).ConfigureAwait(false);
                var usable = await RunOnWebViewThread(async () =>
                    IsJsonSuccess(await FetchApiAsync(apiUrl, linked.Token)))
                    .ConfigureAwait(false);
                if (usable)
                    return true;
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            _log($"Fanbox WebView2 browser challenge timed out after {ChallengeTimeout.TotalMinutes:0} minutes.");
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(
                "Fanbox WebView2 browser challenge was canceled by the caller.",
                ex,
                ct);
        }
        finally
        {
            await RunOnWebViewThread(() =>
            {
                _controller!.IsVisible = false;
                ShowWindow(_hwnd, SW_HIDE);
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }

        return false;
    }

    private async Task<bool> IsApiUsableAsync(string apiUrl)
    {
        try
        {
            return IsJsonSuccess(await FetchApiAsync(apiUrl, CancellationToken.None));
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        var operationsDrained = false;
        lock (_lifetimeLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            _idleShutdownTimer?.Dispose();
            _idleShutdownTimer = null;

            operationsDrained = WaitForActiveOperationsToDrain();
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

    private bool WaitForActiveOperationsToDrain()
    {
        Debug.Assert(Monitor.IsEntered(_lifetimeLock));

        var stopwatch = Stopwatch.StartNew();
        while (_activeOperations > 0)
        {
            var remaining = DisposeDrainTimeout - stopwatch.Elapsed;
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
