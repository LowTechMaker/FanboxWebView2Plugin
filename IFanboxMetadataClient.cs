namespace SceneGallery.Plugin.FanboxWebView2;

internal interface IFanboxMetadataClient
{
    Task<FanboxCreatorData?> FetchCreatorAsync(string creatorId, CancellationToken ct);
    Task<FanboxPostData?> FetchPostAsync(FanboxPostKey key, IReadOnlyList<string> creatorCandidates,
        CancellationToken ct, bool retryOnFailure = true);
}
