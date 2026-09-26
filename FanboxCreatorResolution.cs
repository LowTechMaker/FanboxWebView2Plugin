namespace SceneGallery.Plugin.FanboxWebView2;

/// <summary>The input callback owns UI dispatch and must honor the producer's shutdown token.</summary>
internal sealed class FanboxCreatorResolution(
    FanboxCreatorCatalog catalog,
    Func<string, string, string?, CancellationToken, Task<string?>> requestInput,
    Action<string> log)
{
    internal async Task<FanboxPostData?> RetryAsync(IFanboxMetadataClient client, FanboxPostKey key,
        IReadOnlyList<string> attemptedCreators, CancellationToken ct)
    {
        FanboxPostKey? failedInput = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var input = await RequestAsync(key, attemptedCreators, failedInput, ct).ConfigureAwait(false);
            if (input is null) return null;
            var data = await client.FetchPostAsync(input.Value, [], ct, retryOnFailure: false).ConfigureAwait(false);
            log($"Fanbox WebView2 retry with creator '{input.Value.CreatorId}' for post {input.Value.PostId}: {(data is not null ? "success" : "failed")}");
            if (data is not null)
            {
                catalog.Append(input.Value.CreatorId!);
                return data;
            }
            failedInput = input;
        }
        return null;
    }

    private async Task<FanboxPostKey?> RequestAsync(FanboxPostKey key, IReadOnlyList<string> attemptedCreators,
        FanboxPostKey? failedInput, CancellationToken ct)
    {
        var creators = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(key.CreatorId) && seen.Add(key.CreatorId)) creators.Add(key.CreatorId);
        foreach (var creator in attemptedCreators)
            if (seen.Add(creator)) creators.Add(creator);
        var attempted = creators.Count == 0 ? null : string.Join(", ", creators);
        var message = failedInput is not null
            ? $"剛剛輸入的 {failedInput.Value.CreatorId} / post {failedInput.Value.PostId} 仍然找不到 metadata。\r\n請輸入正確的 Fanbox post 網址，或輸入 creator ID 後沿用 post {key.PostId}："
            : attempted is null
                ? $"Post {key.PostId} 無法自動辨識作者。請輸入該作者的 Fanbox creator ID 或頁面網址："
                : $"Post {key.PostId} 無法用目前的 Fanbox 作者資訊取得 metadata。\r\n已嘗試：{attempted}\r\n請輸入正確的 Fanbox post 網址，或輸入 creator ID 後沿用這個 post id：";
        var input = await requestInput("Fanbox Creator", message, "creatorname", ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(input)) return null;
        var parsedUrl = FanboxFilenameRules.TryParseUrl(input.Trim());
        if (parsedUrl is not null) return FanboxPostKey.Parse(parsedUrl.Id);
        var parsed = FanboxAuthorSettings.ParseCreatorIds(input);
        if (parsed.Count > 0) return new FanboxPostKey(parsed[0], key.PostId);
        log($"Fanbox WebView2 user input '{input}' is not a valid creator id.");
        return null;
    }
}
