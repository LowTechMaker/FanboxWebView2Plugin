using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using SceneGallery.PluginSdk;

[assembly: AssemblyMetadata("PluginDescription", "Imports pixivFANBOX metadata through a WebView2 browser context")]
[assembly: AssemblyMetadata("PluginUpdateUrl", "https://github.com/lowtechmaker/FanboxWebView2Plugin")]

namespace SceneGallery.Plugin.FanboxWebView2;

public sealed class FanboxPlugin : IFolderAuthorProvider, ICardImportProvider, IImportDestinationProvider, IPluginSettingsProvider, IDisposable
{
    private static readonly TimeSpan MinRequestInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxJitter = TimeSpan.FromSeconds(3);

    private IPluginHost? _host;
    private PluginSettings? _settings;
    private FanboxWebView2Client? _client;
    private FanboxMetadataCache? _cache;
    private RateLimiter? _rateLimiter;
    private readonly ConcurrentDictionary<string, Lazy<Task<ArtworkInfo?>>> _artworkInFlight = new();
    private readonly ConcurrentDictionary<string, ArtworkInfo> _unsavedArtworkInfo = new(StringComparer.OrdinalIgnoreCase);

    public string Name => "Fanbox";

    public string Version => typeof(FanboxPlugin).Assembly.GetName().Version?.ToString(3) ?? "2.0.0";

    public string ProviderId => FanboxFilenameRules.ProviderId;

    public string DestinationFolderName => _settings?.DestinationFolderName ?? "Fanbox";

    public bool UsesRatingFolders => false;

    public IReadOnlyList<PluginSettingDefinition> Settings { get; } =
    [
        new(
            "destinationFolderName",
            "Destination folder",
            "Folder inserted below the organized import subfolder. Leave empty to skip the provider folder.",
            PluginSettingValueType.Text,
            "Fanbox"),
        new(
            "openAuthorList",
            "Open author list",
            "Open a text file where each line is one creator URL or ID. Used to resolve gallery-dl style filenames such as 10183170_6.png.",
            PluginSettingValueType.Action,
            "Open"),
        new(
            "clearCache",
            "Clear WebView2 metadata cache",
            "Remove cached Fanbox metadata so the next import re-fetches through WebView2.",
            PluginSettingValueType.Action,
            "Clear"),
    ];

    public void Initialize(IPluginHost host)
    {
        _host = host;
        _settings = PluginSettings.Load(host.StorageDirectory, host.Log);
        _cache = new FanboxMetadataCache(host.StorageDirectory, host.Log);
        _rateLimiter = new RateLimiter(MinRequestInterval, MaxJitter);

        if (!FanboxWebView2Client.IsAvailable())
            host.Log("Fanbox WebView2 runtime is not available.");

        _client = new FanboxWebView2Client(host.StorageDirectory, _rateLimiter, host.Log);
    }

    public ParsedAuthor? TryParseFolderName(string folderName)
        => FanboxFilenameRules.TryParseAuthorFolder(folderName);

    public Task<AuthorInfo?> GetAuthorInfoAsync(AuthorKey key, bool forceRefresh, CancellationToken ct)
    {
        if (key.ProviderId != ProviderId || _client is null || _cache is null)
            return Task.FromResult<AuthorInfo?>(null);

        if (!forceRefresh && _cache.FindByCreatorId(key.Id) is { } cached)
        {
            return Task.FromResult<AuthorInfo?>(new AuthorInfo(
                key,
                cached.AuthorName,
                null,
                GetProfileUrl(key),
                cached.FetchedAt));
        }

        return FetchAuthorAsync(key, ct);
    }

    private async Task<AuthorInfo?> FetchAuthorAsync(AuthorKey key, CancellationToken ct)
    {
        try
        {
            var creator = await _client!.FetchCreatorAsync(key.Id, ct).ConfigureAwait(false);
            return creator is null
                ? null
                : new AuthorInfo(key, creator.Name, null, GetProfileUrl(key), DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _host?.Log($"Fanbox WebView2 author fetch failed for {key.Id}: {ex.Message}");
            return null;
        }
    }

    public string GetProfileUrl(AuthorKey key)
        => $"https://{key.Id}.fanbox.cc/";

    public ArtworkId? TryParseFilename(string fileName)
        => FanboxFilenameRules.TryParseFile(fileName);

    public ArtworkId? TryParseUrl(string url)
        => FanboxFilenameRules.TryParseUrl(url);

    public ArtworkId? TryParseArtworkFolderName(string folderName)
        => FanboxFilenameRules.TryParseArtworkFolder(folderName);

    public string GetArtworkUrl(ArtworkId id)
    {
        var key = FanboxPostKey.Parse(id.Id);
        if (key.CreatorId is not null)
            return $"https://{key.CreatorId}.fanbox.cc/posts/{key.PostId}";

        if (_cache?.TryGetPost(id.Id, out var cached) == true)
            return $"https://{cached.CreatorId}.fanbox.cc/posts/{cached.PostId}";

        return $"https://www.fanbox.cc/";
    }

    public Task<ArtworkInfo?> FetchArtworkInfoAsync(
        ArtworkId id,
        CancellationToken ct,
        bool saveToLocalCache = true)
    {
        if (_client is null || _cache is null || id.ProviderId != ProviderId)
            return Task.FromResult<ArtworkInfo?>(null);

        if (saveToLocalCache && _unsavedArtworkInfo.TryRemove(id.Id, out var unsaved))
            return Task.FromResult<ArtworkInfo?>(unsaved with { IsSavedLocally = true });

        if (_cache.TryGetPost(id.Id, out var cached))
            return Task.FromResult<ArtworkInfo?>(FanboxMetadataCache.ToArtworkInfo(id, cached, isSavedLocally: true));

        var inFlightKey = $"{id.Id}:{saveToLocalCache}";
        var lazy = _artworkInFlight.GetOrAdd(inFlightKey, _ => new Lazy<Task<ArtworkInfo?>>(
            () => FetchArtworkAsync(id, saveToLocalCache, ct)));
        return lazy.Value;
    }

    private async Task<ArtworkInfo?> FetchArtworkAsync(
        ArtworkId id,
        bool saveToLocalCache,
        CancellationToken ct)
    {
        try
        {
            var key = FanboxPostKey.Parse(id.Id);
            var candidates = LoadConfiguredCreators();
            if (key.CreatorId is null)
                _host?.Log($"Fanbox WebView2 resolving post {key.PostId} with configured authors: {string.Join(", ", candidates)}");

            var data = await _client!.FetchPostAsync(key, candidates, ct).ConfigureAwait(false);
            if (data is null) return null;

            var entry = new FanboxMetadataCache.PostEntry(
                data.PostId,
                data.CreatorId,
                data.AuthorName,
                data.Title,
                data.Description,
                data.HasAdultContent,
                data.Tags,
                DateTimeOffset.UtcNow);

            var info = FanboxMetadataCache.ToArtworkInfo(id, entry, saveToLocalCache);
            if (saveToLocalCache)
                _cache!.SetPost(key, entry);
            else
                _unsavedArtworkInfo[id.Id] = info;

            return info;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _host?.Log($"Fanbox WebView2 post fetch failed for {id.Id}: {ex.Message}");
            return null;
        }
        finally
        {
            _artworkInFlight.TryRemove($"{id.Id}:{saveToLocalCache}", out _);
        }
    }

    public string? GetSettingValue(string key) => key switch
    {
        "destinationFolderName" => DestinationFolderName,
        _ => null,
    };

    public void SetSettingValue(string key, string? value)
    {
        if (_host is null || _settings is null)
            return;

        switch (key)
        {
            case "destinationFolderName":
                _settings.DestinationFolderName = value?.Trim() ?? "";
                break;
            case "openAuthorList":
                OpenAuthorListFile();
                return;
            case "clearCache":
                _cache?.Clear();
                _host.Log("Fanbox WebView2 metadata cache cleared.");
                return;
        }

        _settings.Save(_host.StorageDirectory, _host.Log);
    }

    private IReadOnlyList<string> LoadConfiguredCreators()
    {
        var fromSettings = FanboxAuthorSettings.ParseCreatorIds(_settings?.AuthorUrls);
        if (_host is null) return fromSettings;

        var path = GetAuthorListPath();
        if (!File.Exists(path)) return fromSettings;

        try
        {
            var fromFile = FanboxAuthorSettings.ParseCreatorIdsFromLines(File.ReadLines(path));
            return fromSettings.Concat(fromFile)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            _host.Log($"Fanbox WebView2 author list unreadable: {ex.Message}");
            return fromSettings;
        }
    }

    private void OpenAuthorListFile()
    {
        if (_host is null) return;

        var path = GetAuthorListPath();
        try
        {
            if (!File.Exists(path))
            {
                File.WriteAllText(path,
                    "# One Fanbox creator URL or ID per line.\r\n" +
                    "# Examples:\r\n" +
                    "# https://creatorname.fanbox.cc/\r\n" +
                    "# https://www.fanbox.cc/@creatorname\r\n" +
                    "# creatorname\r\n");
            }

            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _host.Log($"Fanbox WebView2 failed to open author list: {ex.Message}");
        }
    }

    private string GetAuthorListPath()
        => Path.Combine(_host!.StorageDirectory, "fanbox-authors.txt");

    public void Dispose()
    {
        _cache?.Dispose();
        _client?.Dispose();
    }
}
