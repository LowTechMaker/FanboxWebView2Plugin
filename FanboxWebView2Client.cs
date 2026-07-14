namespace SceneGallery.Plugin.FanboxWebView2;

internal sealed partial class FanboxWebView2Client : IDisposable
{
    private readonly FanboxWebViewHost _host;
    private readonly FanboxApiClient _apiClient;

    public FanboxWebView2Client(string storageDirectory, RateLimiter rateLimiter, Action<string> log)
    {
        _host = new FanboxWebViewHost(storageDirectory, log);
        _apiClient = new FanboxApiClient(_host, rateLimiter, log);
    }

    public static bool IsAvailable() => FanboxWebViewHost.IsAvailable();

    public async Task<FanboxCreatorData?> FetchCreatorAsync(string creatorId, CancellationToken ct)
        => await _apiClient.FetchCreatorAsync(creatorId, ct).ConfigureAwait(false);

    public async Task<FanboxPostData?> FetchPostAsync(
        FanboxPostKey key,
        IReadOnlyList<string> creatorCandidates,
        CancellationToken ct,
        bool retryOnFailure = true)
        => await _apiClient.FetchPostAsync(key, creatorCandidates, ct, retryOnFailure).ConfigureAwait(false);

    public void Dispose()
        => _host.Dispose();

    internal void Dispose(TimeSpan remainingTime)
        => _host.Dispose(remainingTime);
}
