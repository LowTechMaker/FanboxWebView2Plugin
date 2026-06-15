using System.Collections.Concurrent;
using System.Text.Json;
using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.FanboxWebView2;

internal sealed class FanboxMetadataCache : IDisposable
{
    public sealed record PostEntry(
        string PostId,
        string CreatorId,
        string AuthorName,
        string? Title,
        string? Description,
        bool HasAdultContent,
        IReadOnlyList<string> Tags,
        DateTimeOffset FetchedAt);

    private static readonly TimeSpan SaveDebounce = TimeSpan.FromSeconds(2);
    private readonly ConcurrentDictionary<string, PostEntry> _posts = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _path;
    private readonly Action<string> _log;
    private readonly Timer _saveTimer;
    private readonly Lock _saveLock = new();
    private volatile bool _dirty;

    public FanboxMetadataCache(string storageDirectory, Action<string> log)
    {
        _path = Path.Combine(storageDirectory, "webview2-metadata-cache.json");
        _log = log;
        _saveTimer = new Timer(_ => Flush(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Load();
    }

    public bool TryGetPost(string id, out PostEntry entry)
        => _posts.TryGetValue(id, out entry!);

    public void SetPost(FanboxPostKey requestedKey, PostEntry entry)
    {
        _posts[requestedKey.StableId] = entry;
        _posts[new FanboxPostKey(entry.CreatorId, entry.PostId).StableId] = entry;
        _posts[entry.PostId] = entry;
        _dirty = true;
        _saveTimer.Change(SaveDebounce, Timeout.InfiniteTimeSpan);
    }

    public PostEntry? FindByCreatorId(string creatorId)
        => _posts.Values.FirstOrDefault(p => p.CreatorId.Equals(creatorId, StringComparison.OrdinalIgnoreCase));

    public void Clear()
    {
        _posts.Clear();
        _dirty = true;
        _saveTimer.Change(SaveDebounce, Timeout.InfiniteTimeSpan);
    }

    public static ArtworkInfo ToArtworkInfo(ArtworkId id, PostEntry entry, bool isSavedLocally)
        => new(
            id,
            entry.AuthorName,
            entry.CreatorId,
            entry.Title,
            entry.Description,
            entry.HasAdultContent ? ContentRating.R18 : ContentRating.AllAges,
            entry.Tags.Select(t => new ArtworkTag(t, null)).ToList(),
            entry.FetchedAt,
            isSavedLocally);

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            using var stream = File.OpenRead(_path);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, PostEntry>>(stream);
            if (loaded is null) return;
            foreach (var (key, value) in loaded)
                _posts[key] = value;
        }
        catch (Exception ex)
        {
            _log($"Fanbox WebView2 metadata cache unreadable, starting fresh: {ex.Message}");
        }
    }

    private void Flush()
    {
        if (!_dirty) return;
        _dirty = false;
        try
        {
            lock (_saveLock)
            {
                var temp = _path + ".tmp";
                using (var stream = File.Create(temp))
                    JsonSerializer.Serialize(stream, _posts);
                File.Move(temp, _path, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            _log($"Fanbox WebView2 metadata cache save failed: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _saveTimer.Dispose();
        Flush();
    }
}
