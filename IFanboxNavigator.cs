namespace SceneGallery.Plugin.FanboxWebView2;

internal interface IFanboxNavigator
{
    Task<bool> NavigateAsync(string url, CancellationToken ct);
    Task<string?> FetchPostPageSnapshotJsonAsync(string postUrl, CancellationToken ct);
    Task<FanboxNavigationResult> FetchApiViaNavigationAsync(string apiUrl, string originUrl, CancellationToken ct);
    Task<bool> ShowBrowserForChallengeAsync(string pageUrl, CancellationToken ct, Func<CancellationToken, Task<bool>> probeAsync);
}
