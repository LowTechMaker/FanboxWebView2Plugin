using System.Text.Json;

namespace SceneGallery.Plugin.FanboxWebView2.Tests;

public sealed class FanboxMetadataCachePersistenceTests
{
    private static readonly FanboxPostKey RequestedKey = new("requested", "999");

    [Fact]
    public void FailedWrite_KeepsDirtyAndDoublesBackoff()
    {
        using var directory = new CacheTempDirectory();
        var logs = new List<string>();
        using var cache = new FanboxMetadataCache(
            directory.Path,
            logs.Add,
            (_, _) => throw new IOException("disk unavailable"));
        cache.SetPost(RequestedKey, Entry("Artist"));

        cache.Flush();

        Assert.True(cache.IsDirty);
        Assert.Equal(TimeSpan.FromSeconds(5), cache.RetryDelay);
        cache.Flush();
        Assert.True(cache.IsDirty);
        Assert.Equal(TimeSpan.FromSeconds(10), cache.RetryDelay);
        for (var i = 0; i < 5; i++) cache.Flush();
        Assert.Equal(TimeSpan.FromMinutes(5), cache.RetryDelay);
        Assert.Contains(logs, message => message.Contains("disk unavailable"));
    }

    [Fact]
    public void RetryAfterFailure_PersistsAllKeysAndResetsBackoff()
    {
        using var directory = new CacheTempDirectory();
        var attempts = 0;
        using var cache = new FanboxMetadataCache(directory.Path, _ => { }, (path, serialize) =>
        {
            if (++attempts == 1) throw new IOException("first attempt fails");
            WriteAtomically(path, serialize);
        });
        cache.SetPost(RequestedKey, Entry("Recovered"));

        cache.Flush();
        cache.Flush();

        var persisted = Read(directory.Path);
        Assert.False(cache.IsDirty);
        Assert.Equal(TimeSpan.Zero, cache.RetryDelay);
        Assert.Equal(2, attempts);
        Assert.Equal("Recovered", persisted["requested:999"].AuthorName);
        Assert.Equal("Recovered", persisted["creator:123"].AuthorName);
        Assert.Equal("Recovered", persisted["123"].AuthorName);
    }

    [Fact]
    public void SuccessfulWrite_ClearsDirty()
    {
        using var directory = new CacheTempDirectory();
        using var cache = new FanboxMetadataCache(directory.Path, _ => { }, WriteAtomically);
        cache.SetPost(RequestedKey, Entry("Artist"));

        cache.Flush();

        Assert.False(cache.IsDirty);
        Assert.Equal("Artist", Read(directory.Path)["123"].AuthorName);
    }

    [Fact]
    public void Clear_MarksDirtyAndPersistsEmptyCache()
    {
        using var directory = new CacheTempDirectory();
        using var cache = new FanboxMetadataCache(directory.Path, _ => { }, WriteAtomically);
        cache.SetPost(RequestedKey, Entry("Artist"));
        cache.Flush();

        cache.Clear();

        Assert.True(cache.IsDirty);
        cache.Flush();
        Assert.False(cache.IsDirty);
        Assert.Empty(Read(directory.Path));
    }

    [Fact]
    public void MutationDuringWrite_KeepsDirtyUntilLatestGenerationPersists()
    {
        using var directory = new CacheTempDirectory();
        var attempts = 0;
        FanboxMetadataCache? target = null;
        using var cache = new FanboxMetadataCache(directory.Path, _ => { }, (path, serialize) =>
        {
            WriteAtomically(path, serialize);
            if (++attempts == 1)
                target!.SetPost(RequestedKey, Entry("New"));
        });
        target = cache;
        cache.SetPost(RequestedKey, Entry("Old"));

        cache.Flush();

        Assert.True(cache.IsDirty);
        Assert.Equal("Old", Read(directory.Path)["123"].AuthorName);
        cache.Flush();
        Assert.False(cache.IsDirty);
        Assert.Equal("New", Read(directory.Path)["123"].AuthorName);
    }

    private static FanboxMetadataCache.PostEntry Entry(string authorName)
        => new("123", "creator", authorName, "Title", null, false, [], DateTimeOffset.UtcNow);

    private static Dictionary<string, FanboxMetadataCache.PostEntry> Read(string directory)
    {
        var json = File.ReadAllText(Path.Combine(directory, "webview2-metadata-cache.json"));
        return JsonSerializer.Deserialize<Dictionary<string, FanboxMetadataCache.PostEntry>>(json)!;
    }

    private static void WriteAtomically(string path, Action<Stream> serialize)
    {
        var tempPath = path + ".test.tmp";
        using (var stream = File.Create(tempPath))
            serialize(stream);
        File.Move(tempPath, path, overwrite: true);
    }

    private sealed class CacheTempDirectory : IDisposable
    {
        public CacheTempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "SceneGallery.Plugin.FanboxWebView2.Tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // Best-effort cleanup for a test-only temporary directory.
            }
        }
    }
}
