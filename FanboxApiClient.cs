namespace SceneGallery.Plugin.FanboxWebView2;

internal sealed class FanboxApiClient
{
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20)];

    private readonly IFanboxNavigator _navigator;
    private readonly Action _beginOperation;
    private readonly Action _endOperation;
    private readonly Func<string, CancellationToken, Task<FanboxNavigationResult>> _probe;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly RateLimiter _rateLimiter;
    private readonly Action<string> _log;

    internal FanboxApiClient(IFanboxNavigator navigator, RateLimiter rateLimiter, Action<string> log,
        Action beginOperation, Action endOperation,
        Func<string, CancellationToken, Task<FanboxNavigationResult>> probe,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _navigator = navigator;
        _rateLimiter = rateLimiter;
        _log = log;
        _beginOperation = beginOperation;
        _endOperation = endOperation;
        _probe = probe;
        _delay = delay ?? Task.Delay;
    }

    internal async Task<FanboxCreatorData?> FetchCreatorAsync(string creatorId, CancellationToken ct)
    {
        _beginOperation();
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                using var lease = await _rateLimiter.AcquireAsync(ct).ConfigureAwait(false);

                try
                {
                    var json = await FetchJsonFromCreatorOriginAsync(
                        creatorId,
                        $"https://api.fanbox.cc/creator.get?creatorId={Uri.EscapeDataString(creatorId)}",
                        ct).ConfigureAwait(false);

                    if (json is not null)
                        return FanboxApiModels.ParseCreator(json, creatorId);

                    if (attempt < RetryDelays.Length)
                    {
                        _log($"Fanbox WebView2 creator fetch returned no data for {creatorId}, retrying in {RetryDelays[attempt].TotalSeconds}s");
                        await _delay(RetryDelays[attempt], ct).ConfigureAwait(false);
                        continue;
                    }

                    return null;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (attempt < RetryDelays.Length)
                {
                    _log($"Fanbox WebView2 creator fetch failed for {creatorId}: {ex.Message}, retrying in {RetryDelays[attempt].TotalSeconds}s");
                    await _delay(RetryDelays[attempt], ct).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    throw;
                }
            }
        }
        finally
        {
            _endOperation();
        }
    }

    internal async Task<FanboxPostData?> FetchPostAsync(
        FanboxPostKey key,
        IReadOnlyList<string> creatorCandidates,
        CancellationToken ct,
        bool retryOnFailure = true)
    {
        _beginOperation();
        try
        {
            var creators = BuildCreatorCandidates(key, creatorCandidates);
            if (creators.Count == 0)
            {
                _log($"Fanbox WebView2 cannot fetch post {key.PostId}: no creator id is known. Add creator URLs in plugin settings.");
                return null;
            }

            for (var attempt = 0; ; attempt++)
            {
                using var lease = await _rateLimiter.AcquireAsync(ct).ConfigureAwait(false);

                try
                {
                    foreach (var creatorId in creators)
                    {
                        var data = await FetchPostPageAsync(creatorId, key, ct).ConfigureAwait(false);
                        if (data is not null)
                            return data;
                    }

                    if (retryOnFailure && attempt < RetryDelays.Length)
                    {
                        _log($"Fanbox WebView2 post fetch returned no data for {key.PostId}, retrying in {RetryDelays[attempt].TotalSeconds}s");
                        await _delay(RetryDelays[attempt], ct).ConfigureAwait(false);
                        continue;
                    }

                    return null;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (attempt < RetryDelays.Length)
                {
                    _log($"Fanbox WebView2 post fetch failed for {key.PostId}: {ex.Message}, retrying in {RetryDelays[attempt].TotalSeconds}s");
                    await _delay(RetryDelays[attempt], ct).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    throw;
                }
            }
        }
        finally
        {
            _endOperation();
        }
    }

    private static IReadOnlyList<string> BuildCreatorCandidates(
        FanboxPostKey key,
        IReadOnlyList<string> settingsCandidates)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(key.CreatorId) && seen.Add(key.CreatorId))
            result.Add(key.CreatorId);

        foreach (var candidate in settingsCandidates)
            if (seen.Add(candidate))
                result.Add(candidate);

        return result;
    }

    private async Task<FanboxPostData?> FetchPostPageAsync(
        string creatorId,
        FanboxPostKey key,
        CancellationToken ct)
    {
        var postId = key.PostId;
        var postUrl = $"https://{creatorId}.fanbox.cc/posts/{Uri.EscapeDataString(postId)}";
        var snapshotJson = await _navigator.FetchPostPageSnapshotJsonAsync(postUrl, ct).ConfigureAwait(false);
        if (snapshotJson is null)
        {
            _log($"Fanbox WebView2 could not navigate to {postUrl}");
            return null;
        }

        var snapshot = FanboxPageParser.DeserializeSnapshot(snapshotJson);
        var parseResult = FanboxPageParser.ParsePost(snapshot, postId);
        if (parseResult.Failure == FanboxPageParseFailure.NotFound)
        {
            _log($"Fanbox WebView2 post page was 404 for {postUrl}");
            return null;
        }
        if (parseResult.Failure == FanboxPageParseFailure.MissingCreator)
        {
            _log($"Fanbox WebView2 post page did not expose creator id for {postUrl}: title={FanboxPageParser.SelectMetaTitle(snapshot) ?? ""}; canonical={snapshot.CanonicalUrl ?? ""}; ogUrl={snapshot.OpenGraphUrl ?? ""}");
            return null;
        }
        if (parseResult.Failure == FanboxPageParseFailure.MissingMetadata)
        {
            _log($"Fanbox WebView2 post page did not expose metadata for {postUrl}: {Truncate(snapshot.Text ?? string.Empty, 500)}");
            return null;
        }

        return parseResult.Data;
    }

    private async Task<string?> FetchJsonFromCreatorOriginAsync(
        string creatorId,
        string apiUrl,
        CancellationToken ct)
    {
        var originUrl = $"https://{creatorId}.fanbox.cc/";
        var navigated = await _navigator.NavigateAsync(originUrl, ct).ConfigureAwait(false);
        if (!navigated)
        {
            _log($"Fanbox WebView2 could not navigate to {originUrl}");
            return null;
        }

        var result = await _navigator.FetchApiViaNavigationAsync(apiUrl, originUrl, ct).ConfigureAwait(false);
        if (IsJsonSuccess(result))
            return result.Body!;

        _log($"Fanbox WebView2 fetch returned {result.Status} ({result.ContentType ?? "no content type"}) from {creatorId}: {Truncate(BodyOrEmpty(result), 500)}");

        if (ShouldShowChallenge(result))
        {
            var completed = await _navigator.ShowBrowserForChallengeAsync(
                originUrl,
                ct,
                async probeToken => IsJsonSuccess(await _probe(apiUrl, probeToken).ConfigureAwait(false))).ConfigureAwait(false);
            if (!completed)
                return null;

            result = await _navigator.FetchApiViaNavigationAsync(apiUrl, originUrl, ct).ConfigureAwait(false);
            if (IsJsonSuccess(result))
                return result.Body!;

            _log($"Fanbox WebView2 fetch still returned {result.Status} after browser setup for {creatorId}: {Truncate(BodyOrEmpty(result), 500)}");
        }

        return null;
    }

    private static string Truncate(string text, int maxLength)
    {
        text = text.ReplaceLineEndings(" ").Trim();
        return text.Length <= maxLength ? text : text[..maxLength] + " ... <truncated>";
    }

    private static bool IsJsonSuccess(FanboxNavigationResult result)
        => result.Ok
           && result.ContentType?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true
           && result.Body?.TrimStart().StartsWith('{') == true;

    private static bool ShouldShowChallenge(FanboxNavigationResult result)
        => result.Status is 401 or 403
           || result.ContentType?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true
           || BodyOrEmpty(result).Contains("hcaptcha", StringComparison.OrdinalIgnoreCase)
           || BodyOrEmpty(result).Contains("challenge", StringComparison.OrdinalIgnoreCase);

    private static string BodyOrEmpty(FanboxNavigationResult result)
        => result.Body ?? string.Empty;

}
