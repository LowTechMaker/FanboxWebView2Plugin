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

    private readonly ConcurrentDictionary<string, PostEntry> _posts = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _path;
    private readonly Action<string> _log;
    private readonly DebouncedDiskPersistence _persistence;

    public FanboxMetadataCache(string storageDirectory, Action<string> log)
        : this(storageDirectory, log, AtomicFileWriter.Write)
    {
    }

    internal FanboxMetadataCache(
        string storageDirectory,
        Action<string> log,
        Action<string, Action<Stream>> writeAtomically)
    {
        _path = Path.Combine(storageDirectory, "webview2-metadata-cache.json");
        _log = log;
        _persistence = new DebouncedDiskPersistence(
            _path,
            stream => JsonSerializer.Serialize(stream, _posts),
            ex => _log($"Fanbox WebView2 metadata cache save failed: {ex.Message}"),
            writeAtomically);
        Load();
    }

    public bool TryGetPost(string id, out PostEntry entry)
        => _posts.TryGetValue(id, out entry!);

    public void SetPost(FanboxPostKey requestedKey, PostEntry entry)
    {
        _posts[requestedKey.StableId] = entry;
        _posts[new FanboxPostKey(entry.CreatorId, entry.PostId).StableId] = entry;
        _posts[entry.PostId] = entry;
        _persistence.MarkDirty();
    }

    public PostEntry? FindByCreatorId(string creatorId)
        => _posts.Values.FirstOrDefault(p => p.CreatorId.Equals(creatorId, StringComparison.OrdinalIgnoreCase));

    public void Clear()
    {
        _posts.Clear();
        _persistence.MarkDirty();
    }

    internal bool IsDirty => _persistence.IsDirty;

    internal TimeSpan RetryDelay => _persistence.RetryDelay;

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

    internal void Flush() => _persistence.Flush();

    public void Dispose() => _persistence.Dispose();
}
