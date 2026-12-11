using SceneGallery.PluginCore.WebView;
using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.FanboxWebView2;

/// <summary>
/// SDK adapter and composition root: registers itself as the Fanbox <see cref="IArtworkSource"/>
/// and <see cref="IAuthorSource"/>; provider workflows live in the application services.
/// Name, version and description come from plugin.json, which the SDK build targets generate.
/// </summary>
public sealed class FanboxPlugin : IPlugin, IArtworkSource, IAuthorSource
{
    /// <summary>Manifest browser profile slot (<c>account</c>); the host decides which profile backs it.</summary>
    internal const string ProfileSlot = "account";

    private IPluginContext? _context;
    private IPluginSettings? _settings;
    private FanboxMetadataCache? _cache;
    private FanboxCreatorCatalog? _catalog;
    private FanboxArtworkService? _artwork;
    private FanboxWebView2Client? _client;
    private bool _webViewUnavailableLogged;
    private bool _clientDisposalStarted;
    private CancellationTokenRegistration _stoppingRegistration;
    private readonly object _clientLock = new();
    private readonly SemaphoreSlim _clientCreation = new(1, 1);
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly PluginOperationDrain _operationDrain;
    private readonly IFanboxMetadataClient? _metadataClientOverride;
    private readonly Func<CancellationToken, Task<IFanboxAccountSession?>>? _accountSessionOverride;

    public FanboxPlugin()
    {
        _operationDrain = new PluginOperationDrain(nameof(FanboxPlugin), WebViewPage.DisposeDrainTimeout,
            _shutdownCts.Cancel, DisposeClient, DisposeCache,
            count => _context?.Log.Info(
                $"Fanbox plugin disposal timed out after {WebViewPage.DisposeDrainTimeout.TotalSeconds:0} seconds with {count} active producer(s); deferring cache disposal."),
            ex => _context?.Log.Info($"Fanbox plugin cleanup failed: {ex.Message}"));
    }

    /// <summary>Test seam: no browser. Without <paramref name="accountSession"/> the account slot reports no browser (as if WebView2 were missing).</summary>
    internal FanboxPlugin(IFanboxMetadataClient metadataClient,
        Func<CancellationToken, Task<IFanboxAccountSession?>>? accountSession = null) : this()
    {
        _metadataClientOverride = metadataClient;
        _accountSessionOverride = accountSession;
    }

    public string ProviderId => FanboxFilenameRules.ProviderId;

    public ImportDestination Destination
        => new((_settings?.Get(FanboxSettings.DestinationFolderKey) ?? FanboxSettings.DefaultDestinationFolder).Trim(), false);

    /// <summary>Fanbox has no separate refresh path: cached posts are final until the cache is cleared.</summary>
    public bool CanRefresh => false;

    public Task InitializeAsync(IPluginContext context, CancellationToken ct)
    {
        lock (_clientLock)
        {
            ObjectDisposedException.ThrowIf(_operationDrain.IsDisposing, this);
            if (_context is not null) throw new InvalidOperationException("Fanbox is already initialized.");

            Action<string> log = context.Log.Info;
            FanboxSettings.DefineAndImport(context.Settings, context.StorageDirectory, context.Log.Warn);
            var legacyAuthorUrls = FanboxSettings.ReadLegacyAuthorUrls(context.StorageDirectory, context.Log.Warn);

            _context = context;
            _settings = context.Settings;
            _cache = new FanboxMetadataCache(context.StorageDirectory, log);
            _catalog = new FanboxCreatorCatalog(context.StorageDirectory, () => legacyAuthorUrls, log);
            var resolution = new FanboxCreatorResolution(_catalog, context.User.RequestTextAsync, log);
            _artwork = new FanboxArtworkService(_cache, GetClientAsync, _catalog, resolution,
                _operationDrain, _shutdownCts.Token, log);
            _stoppingRegistration = context.Stopping.Register(_shutdownCts.Cancel);

            context.AddAction(new PluginAction("openAuthorList", "Open author list",
                "Open a text file where each line is one creator URL or ID. Used to resolve gallery-dl style filenames such as 10183170_6.png.",
                "Open", OpenAuthorListAsync));
            context.AddAction(new PluginAction("clearCache", "Clear WebView2 metadata cache",
                "Remove cached Fanbox metadata so the next import re-fetches through WebView2.",
                "Clear", ClearCacheAsync));
            // Sign-in state of slot "account": the actions and the status share the plugin's one browser
            // client, the operation drain, and the shutdown token that context.Stopping cancels.
            var account = new FanboxAccount(GetAccountSessionAsync, _operationDrain, _shutdownCts.Token, log);
            context.AddAction(new PluginAction(FanboxAccount.SignInActionKey, FanboxAccount.SignInLabel,
                FanboxAccount.SignInDescription, "Sign in", account.SignInAsync));
            context.AddAction(new PluginAction(FanboxAccount.SignOutActionKey, FanboxAccount.SignOutLabel,
                FanboxAccount.SignOutDescription, "Sign out", account.SignOutAsync));
            context.Register<IArtworkSource>(this);
            context.Register<IAuthorSource>(this);
            context.Register<IAccountStatus>(account);
        }
        return Task.CompletedTask;
    }

    ArtworkId? IArtworkSource.TryParseFilename(string fileName) => FanboxFilenameRules.TryParseFile(fileName);
    ArtworkId? IArtworkSource.TryParseFolderName(string folderName) => FanboxFilenameRules.TryParseArtworkFolder(folderName);
    public ArtworkId? TryParseUrl(string url) => FanboxFilenameRules.TryParseUrl(url);

    public string GetArtworkUrl(ArtworkId id)
    {
        var key = FanboxPostKey.Parse(id.Id);
        if (key.CreatorId is not null) return $"https://{key.CreatorId}.fanbox.cc/posts/{key.PostId}";
        return _cache?.TryGetPost(id.Id, out var cached) == true
            ? $"https://{cached.CreatorId}.fanbox.cc/posts/{cached.PostId}"
            : "https://www.fanbox.cc/";
    }

    /// <remarks>
    /// Fetch and refresh were one path in 1.x (<c>BypassCache</c> is ignored because <see cref="CanRefresh"/> is
    /// false). The service reports no answer as null and does not tell "post gone" from "could not ask", so every
    /// null is <see cref="ArtworkFetchResult.Failed"/>: the host asks again later instead of giving up for good.
    /// </remarks>
    public async Task<ArtworkFetchResult> FetchAsync(ArtworkId id, ArtworkFetchOptions options, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_operationDrain.IsDisposing, this);
        var artwork = _artwork;
        if (artwork is null) return ArtworkFetchResult.Failed;
        try
        {
            var info = await artwork.FetchAsync(id, ct, options.PersistLocally).ConfigureAwait(false);
            return info is null ? ArtworkFetchResult.Failed : ArtworkFetchResult.Found(info);
        }
        catch (ObjectDisposedException)
        {
            // Shutting down: report it as the caller's cancellation when they asked, otherwise as no answer.
            ct.ThrowIfCancellationRequested();
            return ArtworkFetchResult.Failed;
        }
    }

    ParsedAuthor? IAuthorSource.TryParseFolderName(string folderName) => FanboxFilenameRules.TryParseAuthorFolder(folderName);

    public string GetProfileUrl(AuthorKey key) => $"https://{key.Id}.fanbox.cc/";

    public Task<AuthorInfo?> GetAuthorAsync(AuthorKey key, bool forceRefresh, CancellationToken ct)
        => _operationDrain.IsDisposing
            ? Task.FromException<AuthorInfo?>(new ObjectDisposedException(nameof(FanboxPlugin)))
            : _artwork?.GetAuthorAsync(key, forceRefresh, ct) ?? Task.FromResult<AuthorInfo?>(null);

    private async Task OpenAuthorListAsync(CancellationToken ct)
    {
        var context = _context;
        var path = _catalog?.PrepareListFile();
        if (context is null || path is null) return;
        try
        {
            await context.User.OpenAsync(path).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.Log.Info($"Fanbox WebView2 failed to open author list: {ex.Message}");
            throw;
        }
    }

    private async Task ClearCacheAsync(CancellationToken ct)
    {
        var cache = _cache;
        if (cache is null) return;
        await _operationDrain.RunProducerAsync(() => { cache.Clear(); return Task.FromResult(true); }).ConfigureAwait(false);
        _context?.Log.Info("Fanbox WebView2 metadata cache cleared.");
    }

    /// <summary>
    /// The browser client is created on first use: acquiring the profile lease is an await and the
    /// browser is not needed for cached posts. It then lives until the plugin is disposed (the page itself
    /// closes after one idle minute and reopens on demand).
    /// </summary>
    private async Task<IFanboxMetadataClient?> GetClientAsync(CancellationToken ct)
    {
        lock (_clientLock)
        {
            if (_clientDisposalStarted) throw new ObjectDisposedException(nameof(FanboxPlugin));
            if (_metadataClientOverride is not null) return _metadataClientOverride;
        }
        return await GetBrowserClientAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The same browser client the fetches use (one page and one lease per plugin), seen as the account session.</summary>
    private async Task<IFanboxAccountSession?> GetAccountSessionAsync(CancellationToken ct)
    {
        lock (_clientLock)
        {
            if (_clientDisposalStarted) throw new ObjectDisposedException(nameof(FanboxPlugin));
        }
        if (_accountSessionOverride is not null) return await _accountSessionOverride(ct).ConfigureAwait(false);
        if (_metadataClientOverride is not null) return null;
        return await GetBrowserClientAsync(ct).ConfigureAwait(false);
    }

    private async Task<FanboxWebView2Client?> GetBrowserClientAsync(CancellationToken ct)
    {
        lock (_clientLock)
        {
            if (_clientDisposalStarted) throw new ObjectDisposedException(nameof(FanboxPlugin));
            if (_client is not null) return _client;
            if (_context is null) return null;
        }

        await _clientCreation.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_clientLock)
            {
                if (_clientDisposalStarted) throw new ObjectDisposedException(nameof(FanboxPlugin));
                if (_client is not null) return _client;
            }

            var context = _context!;
            if (!FanboxWebView2Client.IsAvailable())
            {
                if (!_webViewUnavailableLogged) { context.Log.Info("Fanbox WebView2 runtime is not available."); _webViewUnavailableLogged = true; }
                return null;
            }

            var lease = await context.Browser.AcquireAsync(ProfileSlot, ct).ConfigureAwait(false);
            FanboxWebView2Client client;
            try
            {
                client = new FanboxWebView2Client(lease,
                    new RateLimiter(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)), context.Log.Info);
            }
            catch
            {
                await lease.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            var disposedMeanwhile = false;
            lock (_clientLock)
            {
                if (_clientDisposalStarted) disposedMeanwhile = true;
                else _client = client;
            }
            if (disposedMeanwhile)
            {
                // Disposal began while the lease was being acquired; nobody else owns this client.
                _ = client.BeginDispose(new DisposalDeadline(WebViewPage.DisposeDrainTimeout));
                throw new ObjectDisposedException(nameof(FanboxPlugin));
            }
            return client;
        }
        finally { _clientCreation.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        // Dispose waits for in-flight work up to its own deadline; keep that off the host's thread.
        await Task.Run(_operationDrain.Dispose).ConfigureAwait(false);
    }

    private Task DisposeClient(DisposalDeadline deadline)
    {
        FanboxWebView2Client? client;
        lock (_clientLock) { _clientDisposalStarted = true; client = _client; }
        return client?.BeginDispose(deadline) ?? Task.CompletedTask;
    }

    private void DisposeCache()
    {
        try { _cache?.Dispose(); }
        finally
        {
            _stoppingRegistration.Dispose();
            _shutdownCts.Dispose();
        }
    }
}
