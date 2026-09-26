using System.Diagnostics;
using System.Reflection;
using SceneGallery.PluginSdk;

[assembly: AssemblyMetadata("PluginDescription", "Imports pixivFANBOX metadata through a WebView2 browser context")]
[assembly: AssemblyMetadata("PluginUpdateUrl", "https://github.com/lowtechmaker/FanboxWebView2Plugin")]

namespace SceneGallery.Plugin.FanboxWebView2;

/// <summary>SDK adapter and composition root; provider workflows live in the application services.</summary>
public sealed class FanboxPlugin : IFolderAuthorProvider, ICardImportProvider, IImportDestinationProvider, IPluginSettingsProvider, IDisposable
{
    private IPluginHost? _host;
    private PluginSettings? _settings;
    private FanboxWebView2Client? _client;
    private FanboxMetadataCache? _cache;
    private FanboxCreatorCatalog? _catalog;
    private FanboxArtworkService? _artwork;
    private bool _webViewUnavailableLogged;
    private bool _clientDisposalStarted;
    private readonly object _clientLock = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly FanboxPluginOperationDrain _operationDrain;
    private readonly IFanboxMetadataClient? _metadataClientOverride;

    public FanboxPlugin()
    {
        _operationDrain = new FanboxPluginOperationDrain(FanboxWebViewHost.DisposeDrainTimeout,
            _shutdownCts.Cancel, DisposeClient, DisposeCache, count => _host?.Log(
                $"Fanbox plugin disposal timed out after {FanboxWebViewHost.DisposeDrainTimeout.TotalSeconds:0} seconds with {count} active producer(s); deferring cache disposal."),
            ex => _host?.Log($"Fanbox plugin cleanup failed: {ex.Message}"));
    }

    internal FanboxPlugin(IFanboxMetadataClient metadataClient) : this() => _metadataClientOverride = metadataClient;

    public string Name => "Fanbox";
    public string Version => typeof(FanboxPlugin).Assembly.GetName().Version?.ToString(3) ?? "2.0.0";
    public string ProviderId => FanboxFilenameRules.ProviderId;
    public string DestinationFolderName => _settings?.DestinationFolderName ?? "Fanbox";
    public bool UsesRatingFolders => false;
    public IReadOnlyList<PluginSettingDefinition> Settings { get; } =
    [
        new("destinationFolderName", "Destination folder",
            "Folder inserted below the organized import subfolder. Leave empty to skip the provider folder.", PluginSettingValueType.Text, "Fanbox"),
        new("openAuthorList", "Open author list",
            "Open a text file where each line is one creator URL or ID. Used to resolve gallery-dl style filenames such as 10183170_6.png.", PluginSettingValueType.Action, "Open"),
        new("clearCache", "Clear WebView2 metadata cache",
            "Remove cached Fanbox metadata so the next import re-fetches through WebView2.", PluginSettingValueType.Action, "Clear"),
    ];

    public void Initialize(IPluginHost host)
    {
        lock (_clientLock)
        {
            ObjectDisposedException.ThrowIf(_operationDrain.IsDisposing, this);
            if (_host is not null) throw new InvalidOperationException("Fanbox is already initialized.");
            _host = host;
            _settings = PluginSettings.Load(host.StorageDirectory, host.Log);
            _cache = new FanboxMetadataCache(host.StorageDirectory, host.Log);
            _catalog = new FanboxCreatorCatalog(host.StorageDirectory, () => _settings.AuthorUrls, host.Log);
            var resolution = new FanboxCreatorResolution(_catalog, host.RequestInputAsync, host.Log);
            _artwork = new FanboxArtworkService(_cache, GetClient, _catalog, resolution,
                _operationDrain, _shutdownCts.Token, host.Log);
        }
    }

    public ParsedAuthor? TryParseFolderName(string folderName) => FanboxFilenameRules.TryParseAuthorFolder(folderName);
    public string GetProfileUrl(AuthorKey key) => $"https://{key.Id}.fanbox.cc/";
    public ArtworkId? TryParseFilename(string fileName) => FanboxFilenameRules.TryParseFile(fileName);
    public ArtworkId? TryParseUrl(string url) => FanboxFilenameRules.TryParseUrl(url);
    public ArtworkId? TryParseArtworkFolderName(string folderName) => FanboxFilenameRules.TryParseArtworkFolder(folderName);

    public string GetArtworkUrl(ArtworkId id)
    {
        var key = FanboxPostKey.Parse(id.Id);
        if (key.CreatorId is not null) return $"https://{key.CreatorId}.fanbox.cc/posts/{key.PostId}";
        return _cache?.TryGetPost(id.Id, out var cached) == true
            ? $"https://{cached.CreatorId}.fanbox.cc/posts/{cached.PostId}"
            : "https://www.fanbox.cc/";
    }

    public Task<AuthorInfo?> GetAuthorInfoAsync(AuthorKey key, bool forceRefresh, CancellationToken ct)
        => _operationDrain.IsDisposing
            ? Task.FromException<AuthorInfo?>(new ObjectDisposedException(nameof(FanboxPlugin)))
            : _artwork?.GetAuthorAsync(key, forceRefresh, ct) ?? Task.FromResult<AuthorInfo?>(null);

    public Task<ArtworkInfo?> FetchArtworkInfoAsync(ArtworkId id, CancellationToken ct, bool saveToLocalCache = true)
        => _operationDrain.IsDisposing
            ? Task.FromException<ArtworkInfo?>(new ObjectDisposedException(nameof(FanboxPlugin)))
            : _artwork?.FetchAsync(id, ct, saveToLocalCache) ?? Task.FromResult<ArtworkInfo?>(null);

    public string? GetSettingValue(string key) => key == "destinationFolderName" ? DestinationFolderName : null;

    public void SetSettingValue(string key, string? value)
    {
        if (_host is null || _settings is null || _operationDrain.IsDisposing) return;
        switch (key)
        {
            case "destinationFolderName": _settings.DestinationFolderName = value?.Trim() ?? ""; break;
            case "openAuthorList":
                _catalog?.Open(path => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }));
                return;
            case "clearCache":
                _operationDrain.RunProducerAsync(() => { _cache?.Clear(); return Task.FromResult(true); }).GetAwaiter().GetResult();
                _host.Log("Fanbox WebView2 metadata cache cleared.");
                return;
        }
        _settings.Save(_host.StorageDirectory, _host.Log);
    }

    private IFanboxMetadataClient? GetClient()
    {
        lock (_clientLock)
        {
            if (_clientDisposalStarted) throw new ObjectDisposedException(nameof(FanboxPlugin));
            if (_metadataClientOverride is not null) return _metadataClientOverride;
            if (_client is not null) return _client;
            if (_host is null) return null;
            if (!FanboxWebView2Client.IsAvailable())
            {
                if (!_webViewUnavailableLogged) { _host.Log("Fanbox WebView2 runtime is not available."); _webViewUnavailableLogged = true; }
                return null;
            }
            return _client = new FanboxWebView2Client(_host.StorageDirectory,
                new RateLimiter(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)), _host.Log);
        }
    }

    public void Dispose() => _operationDrain.Dispose();

    private Task DisposeClient(DisposalDeadline deadline)
    {
        FanboxWebView2Client? client;
        lock (_clientLock) { _clientDisposalStarted = true; client = _client; }
        return client?.BeginDispose(deadline) ?? Task.CompletedTask;
    }

    private void DisposeCache()
    {
        try { _cache?.Dispose(); }
        finally { _shutdownCts.Dispose(); }
    }
}
