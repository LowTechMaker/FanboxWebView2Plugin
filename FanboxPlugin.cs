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
    private bool _webViewUnavailableLogged;
    private bool _clientDisposalStarted;
    private readonly object _clientLock = new();
    private readonly FanboxPluginOperationDrain _operationDrain;
    private readonly ConcurrentDictionary<string, Lazy<Task<ArtworkInfo?>>> _artworkInFlight = new();
    private readonly ConcurrentDictionary<string, ArtworkInfo> _unsavedArtworkInfo = new(StringComparer.OrdinalIgnoreCase);

    public FanboxPlugin()
    {
        _operationDrain = new FanboxPluginOperationDrain(
            FanboxWebViewHost.DisposeDrainTimeout,
            DisposeClient,
            DisposeCache,
            LogDrainTimeout);
    }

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
    }

    public ParsedAuthor? TryParseFolderName(string folderName)
        => FanboxFilenameRules.TryParseAuthorFolder(folderName);

    public Task<AuthorInfo?> GetAuthorInfoAsync(AuthorKey key, bool forceRefresh, CancellationToken ct)
    {
        if (_operationDrain.IsDisposing)
            return Task.FromException<AuthorInfo?>(new ObjectDisposedException(nameof(FanboxPlugin)));

        if (key.ProviderId != ProviderId || _cache is null)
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

        var client = GetClient();
        return client is null
            ? Task.FromResult<AuthorInfo?>(null)
            : FetchAuthorAsync(client, key, ct);
    }

    private async Task<AuthorInfo?> FetchAuthorAsync(FanboxWebView2Client client, AuthorKey key, CancellationToken ct)
    {
        try
        {
            var creator = await client.FetchCreatorAsync(key.Id, ct).ConfigureAwait(false);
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
        if (_operationDrain.IsDisposing)
            return Task.FromException<ArtworkInfo?>(new ObjectDisposedException(nameof(FanboxPlugin)));

        if (_cache is null || id.ProviderId != ProviderId)
            return Task.FromResult<ArtworkInfo?>(null);

        if (saveToLocalCache && _unsavedArtworkInfo.TryRemove(id.Id, out var unsaved))
            return Task.FromResult<ArtworkInfo?>(unsaved with { IsSavedLocally = true });

        if (_cache.TryGetPost(id.Id, out var cached))
            return Task.FromResult<ArtworkInfo?>(FanboxMetadataCache.ToArtworkInfo(id, cached, isSavedLocally: true));

        var inFlightKey = $"{id.Id}:{saveToLocalCache}";
        var lazy = _artworkInFlight.GetOrAdd(inFlightKey, _ => new Lazy<Task<ArtworkInfo?>>(
            () => _operationDrain.RunProducerAsync(
                () => ProduceArtworkAsync(id, saveToLocalCache, CancellationToken.None))));
        return lazy.Value.WaitAsync(ct);
    }

    private async Task<ArtworkInfo?> ProduceArtworkAsync(
        ArtworkId id,
        bool saveToLocalCache,
        CancellationToken ct)
    {
        try
        {
            var client = GetClient();
            return client is null
                ? null
                : await FetchArtworkAsync(client, id, saveToLocalCache, ct).ConfigureAwait(false);
        }
        finally
        {
            _artworkInFlight.TryRemove($"{id.Id}:{saveToLocalCache}", out _);
        }
    }

    private async Task<ArtworkInfo?> FetchArtworkAsync(
        FanboxWebView2Client client,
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

            var data = await client.FetchPostAsync(
                key,
                candidates,
                ct,
                retryOnFailure: key.CreatorId is not null).ConfigureAwait(false);

            if (data is null)
            {
                _host?.Log($"Fanbox WebView2 fetch failed for post {key.PostId}, requesting user input.");
                data = await RequestCreatorAndRetryAsync(client, key, candidates, ct).ConfigureAwait(false);
            }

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

    private async Task<FanboxPostData?> RequestCreatorAndRetryAsync(
        FanboxWebView2Client client,
        FanboxPostKey key,
        IReadOnlyList<string> attemptedCreators,
        CancellationToken ct)
    {
        FanboxPostKey? failedInput = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var userInput = await RequestCreatorFromUserAsync(key, attemptedCreators, failedInput, ct).ConfigureAwait(false);
            if (userInput is null) return null;

            var data = await client.FetchPostAsync(
                userInput.Value,
                [],
                ct,
                retryOnFailure: false).ConfigureAwait(false);
            _host?.Log($"Fanbox WebView2 retry with creator '{userInput.Value.CreatorId}' for post {userInput.Value.PostId}: {(data is not null ? "success" : "failed")}");
            if (data is not null)
            {
                AppendCreatorToAuthorList(userInput.Value.CreatorId!);
                return data;
            }

            failedInput = userInput;
        }

        return null;
    }

    private async Task<FanboxPostKey?> RequestCreatorFromUserAsync(
        FanboxPostKey key,
        IReadOnlyList<string> attemptedCreators,
        FanboxPostKey? failedInput,
        CancellationToken ct)
    {
        if (_host is null) return null;

        var attempted = GetAttemptedCreatorSummary(key, attemptedCreators);
        var message = failedInput is not null
            ? $"剛剛輸入的 {failedInput.Value.CreatorId} / post {failedInput.Value.PostId} 仍然找不到 metadata。\r\n請輸入正確的 Fanbox post 網址，或輸入 creator ID 後沿用 post {key.PostId}："
            : attempted is null
                ? $"Post {key.PostId} 無法自動辨識作者。請輸入該作者的 Fanbox creator ID 或頁面網址："
                : $"Post {key.PostId} 無法用目前的 Fanbox 作者資訊取得 metadata。\r\n已嘗試：{attempted}\r\n請輸入正確的 Fanbox post 網址，或輸入 creator ID 後沿用這個 post id：";

        var input = await _host.RequestInputAsync(
            "Fanbox Creator",
            message,
            "creatorname",
            ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(input)) return null;

        var parsedUrl = FanboxFilenameRules.TryParseUrl(input.Trim());
        if (parsedUrl is not null)
            return FanboxPostKey.Parse(parsedUrl.Id);

        var parsed = FanboxAuthorSettings.ParseCreatorIds(input);
        if (parsed.Count > 0) return new FanboxPostKey(parsed[0], key.PostId);

        _host.Log($"Fanbox WebView2 user input '{input}' is not a valid creator id.");
        return null;
    }

    private static string? GetAttemptedCreatorSummary(FanboxPostKey key, IReadOnlyList<string> attemptedCreators)
    {
        var creators = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(key.CreatorId) && seen.Add(key.CreatorId))
            creators.Add(key.CreatorId);

        foreach (var creator in attemptedCreators)
            if (seen.Add(creator))
                creators.Add(creator);

        return creators.Count == 0 ? null : string.Join(", ", creators);
    }

    private void AppendCreatorToAuthorList(string creatorId)
    {
        if (_host is null) return;

        if (LoadConfiguredCreators().Contains(creatorId, StringComparer.OrdinalIgnoreCase))
        {
            _host.Log($"Fanbox WebView2 creator '{creatorId}' is already in the author list.");
            return;
        }

        var url = $"https://{creatorId}.fanbox.cc/";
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

            File.AppendAllText(path, url + "\r\n");
            _host.Log($"Fanbox WebView2 added creator '{url}' to author list.");
        }
        catch (Exception ex)
        {
            _host.Log($"Fanbox WebView2 failed to save creator to author list: {ex.Message}");
        }
    }

    private string GetAuthorListPath()
        => Path.Combine(_host!.StorageDirectory, "fanbox-authors.txt");

    private FanboxWebView2Client? GetClient()
    {
        lock (_clientLock)
        {
            if (_clientDisposalStarted)
                throw new ObjectDisposedException(nameof(FanboxPlugin));

            if (_client is not null)
                return _client;

            if (_host is null || _rateLimiter is null)
                return null;

            if (!FanboxWebView2Client.IsAvailable())
            {
                if (!_webViewUnavailableLogged)
                {
                    _host.Log("Fanbox WebView2 runtime is not available.");
                    _webViewUnavailableLogged = true;
                }

                return null;
            }

            _client = new FanboxWebView2Client(_host.StorageDirectory, _rateLimiter, _host.Log);
            return _client;
        }
    }

    public void Dispose()
        => _operationDrain.Dispose();

    private void DisposeClient(TimeSpan remainingTime)
    {
        lock (_clientLock)
        {
            _clientDisposalStarted = true;
            _client?.Dispose(remainingTime);
        }
    }

    private void DisposeCache()
        => _cache?.Dispose();

    private void LogDrainTimeout(int activeProducerCount)
        => _host?.Log(
            $"Fanbox plugin disposal timed out after {FanboxWebViewHost.DisposeDrainTimeout.TotalSeconds:0} seconds " +
            $"with {activeProducerCount} active producer(s); deferring cache disposal.");
}
