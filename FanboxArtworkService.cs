using System.Collections.Concurrent;
using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.FanboxWebView2;

internal sealed class FanboxArtworkService(
    FanboxMetadataCache cache,
    Func<CancellationToken, Task<IFanboxMetadataClient?>> getClient,
    FanboxCreatorCatalog catalog,
    FanboxCreatorResolution resolution,
    PluginOperationDrain drain,
    CancellationToken shutdownToken,
    Action<string> log)
{
    private readonly ConcurrentDictionary<string, Lazy<Task<ArtworkInfo?>>> _inFlight = new();
    // Keep the provider data: ArtworkInfo.Id is the requested ID and can differ from the resolved post.
    private readonly ConcurrentDictionary<string, FanboxMetadataCache.PostEntry> _previews = new(StringComparer.OrdinalIgnoreCase);

    internal Task<ArtworkInfo?> FetchAsync(ArtworkId id, CancellationToken ct, bool save)
    {
        if (drain.IsDisposing) return Task.FromException<ArtworkInfo?>(new ObjectDisposedException(nameof(FanboxPlugin)));
        if (id.ProviderId != FanboxFilenameRules.ProviderId) return Task.FromResult<ArtworkInfo?>(null);
        var inFlightKey = $"{id.Id}:{save}";
        var lazy = _inFlight.GetOrAdd(inFlightKey, _ => new Lazy<Task<ArtworkInfo?>>(
            () => drain.RunProducerAsync(() => ProduceAsync(id, save, inFlightKey))));
        return lazy.Value.WaitAsync(ct);
    }

    private async Task<ArtworkInfo?> ProduceAsync(ArtworkId id, bool save, string inFlightKey)
    {
        try
        {
            var key = FanboxPostKey.Parse(id.Id);
            if (save && _previews.TryRemove(id.Id, out var preview))
            {
                cache.SetPost(key, preview);
                return FanboxArtworkMapper.ToArtworkInfo(id, preview, true);
            }
            if (cache.TryGetPost(id.Id, out var cached))
                return FanboxArtworkMapper.ToArtworkInfo(id, cached, true);
            // Shared producer: it must not depend on one caller's token, only on shutdown.
            var client = await getClient(shutdownToken).ConfigureAwait(false);
            if (client is null) return null;
            var candidates = catalog.Load();
            if (key.CreatorId is null)
                log($"Fanbox WebView2 resolving post {key.PostId} with configured authors: {string.Join(", ", candidates)}");
            var data = await client.FetchPostAsync(key, candidates, shutdownToken,
                retryOnFailure: key.CreatorId is not null).ConfigureAwait(false);
            if (data is null)
            {
                log($"Fanbox WebView2 fetch failed for post {key.PostId}, requesting user input.");
                data = await resolution.RetryAsync(client, key, candidates, shutdownToken).ConfigureAwait(false);
            }
            if (data is null) return null;
            var entry = new FanboxMetadataCache.PostEntry(data.PostId, data.CreatorId, data.AuthorName,
                data.Title, data.Description, data.HasAdultContent, data.Tags, DateTimeOffset.UtcNow);
            if (save) cache.SetPost(key, entry);
            else _previews[id.Id] = entry;
            return FanboxArtworkMapper.ToArtworkInfo(id, entry, save);
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            log($"Fanbox WebView2 post fetch failed for {id.Id}: {ex.Message}");
            return null;
        }
        finally { _inFlight.TryRemove(inFlightKey, out _); }
    }

    internal Task<AuthorInfo?> GetAuthorAsync(AuthorKey key, bool forceRefresh, CancellationToken ct)
    {
        if (drain.IsDisposing) return Task.FromException<AuthorInfo?>(new ObjectDisposedException(nameof(FanboxPlugin)));
        if (key.ProviderId != FanboxFilenameRules.ProviderId) return Task.FromResult<AuthorInfo?>(null);
        return drain.RunProducerAsync(async () =>
        {
            if (!forceRefresh && cache.FindByCreatorId(key.Id) is { } cached)
                return new AuthorInfo(key, cached.AuthorName, null, $"https://{key.Id}.fanbox.cc/", cached.FetchedAt);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdownToken);
            try
            {
                var client = await getClient(linked.Token).ConfigureAwait(false);
                if (client is null) return null;
                var creator = await client.FetchCreatorAsync(key.Id, linked.Token).ConfigureAwait(false);
                return creator is null ? null : new AuthorInfo(key, creator.Name, null,
                    $"https://{key.Id}.fanbox.cc/", DateTimeOffset.UtcNow);
            }
            catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested) { return null; }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                log($"Fanbox WebView2 author fetch failed for {key.Id}: {ex.Message}");
                return null;
            }
        });
    }
}
