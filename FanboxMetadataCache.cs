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
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, PostEntry> _posts = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _path;
    private readonly Action<string> _log;
    private readonly Timer _saveTimer;
    private readonly Lock _saveLock = new();
    private readonly Action<string, Action<Stream>> _writeAtomically;
    private bool _dirty;
    private bool _disposed;
    private long _generation;
    private TimeSpan _retryDelay;

    public FanboxMetadataCache(string storageDirectory, Action<string> log)
        : this(storageDirectory, log, WriteAtomically)
    {
    }

    internal FanboxMetadataCache(
        string storageDirectory,
        Action<string> log,
        Action<string, Action<Stream>> writeAtomically)
    {
        _path = Path.Combine(storageDirectory, "webview2-metadata-cache.json");
        _log = log;
        _writeAtomically = writeAtomically;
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
        MarkDirty();
    }

    public PostEntry? FindByCreatorId(string creatorId)
        => _posts.Values.FirstOrDefault(p => p.CreatorId.Equals(creatorId, StringComparison.OrdinalIgnoreCase));

    public void Clear()
    {
        _posts.Clear();
        MarkDirty();
    }

    internal bool IsDirty
    {
        get
        {
            lock (_saveLock)
                return _dirty;
        }
    }

    internal TimeSpan RetryDelay
    {
        get
        {
            lock (_saveLock)
                return _retryDelay;
        }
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

    private void MarkDirty()
    {
        Interlocked.Increment(ref _generation);
        lock (_saveLock)
        {
            _dirty = true;
            ScheduleFlush(SaveDebounce);
        }
    }

    internal void Flush()
    {
        lock (_saveLock)
        {
            if (!_dirty) return;

            var generation = Volatile.Read(ref _generation);
            try
            {
                _writeAtomically(_path, stream => JsonSerializer.Serialize(stream, _posts));
                _retryDelay = TimeSpan.Zero;
                if (generation == Volatile.Read(ref _generation))
                {
                    _dirty = false;
                }
                else
                {
                    _dirty = true;
                    ScheduleFlush(SaveDebounce);
                }
            }
            catch (Exception ex)
            {
                _dirty = true;
                _retryDelay = _retryDelay == TimeSpan.Zero
                    ? InitialRetryDelay
                    : TimeSpan.FromTicks(Math.Min(_retryDelay.Ticks * 2, MaxRetryDelay.Ticks));
                ScheduleFlush(_retryDelay);
                _log($"Fanbox WebView2 metadata cache save failed: {ex.Message}");
            }
        }
    }

    private void ScheduleFlush(TimeSpan delay)
    {
        if (!_disposed)
            _saveTimer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private static void WriteAtomically(string path, Action<Stream> serialize)
    {
        var tempPath = path + ".tmp";
        using (var stream = File.Create(tempPath))
            serialize(stream);
        File.Move(tempPath, path, overwrite: true);
    }

    public void Dispose()
    {
        lock (_saveLock)
        {
            if (_disposed) return;
            _disposed = true;
            _saveTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        Flush();
        _saveTimer.Dispose();
    }
}
