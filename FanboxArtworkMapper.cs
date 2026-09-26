using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.FanboxWebView2;

internal static class FanboxArtworkMapper
{
    internal static ArtworkInfo ToArtworkInfo(ArtworkId id, FanboxMetadataCache.PostEntry entry, bool isSavedLocally)
        => new(id, entry.AuthorName, entry.CreatorId, entry.Title, entry.Description,
            entry.HasAdultContent ? ContentRating.R18 : ContentRating.AllAges,
            entry.Tags.Select(t => new ArtworkTag(t, null)).ToList(), entry.FetchedAt, isSavedLocally);
}
