namespace SceneGallery.Plugin.FanboxWebView2;

/// <summary>
/// The browser profile behind slot <c>account</c>, as the Sign in / Sign out actions and the
/// account status see it (production: <see cref="FanboxWebView2Client"/>). Every member answers
/// with a yes/no or nothing at all: cookie values and account ids never leave the implementation.
/// </summary>
internal interface IFanboxAccountSession
{
    /// <summary>Whether the profile is shared with another plugin (by default Pixiv, on <c>pixiv-account</c>).</summary>
    bool IsShared { get; }

    /// <summary>Whether the profile holds a signed-in Fanbox session. Reads cookies only; no navigation, no window.</summary>
    Task<bool> HasSessionAsync(CancellationToken ct);

    /// <summary>Keeps the browser open (no idle close) until the matching <see cref="EndOperation"/>.</summary>
    void BeginOperation();

    void EndOperation();

    /// <summary>Shows the browser as a window on <paramref name="url"/> so the user can sign in.</summary>
    Task ShowLoginWindowAsync(string url);

    Task HideLoginWindowAsync();

    /// <summary>Deletes every cookie of the profile and nothing else (used on a shared profile).</summary>
    Task DeleteCookiesAsync(CancellationToken ct);

    /// <summary>Clears all browsing data of the profile (used when the profile is Fanbox's own).</summary>
    Task ClearBrowsingDataAsync(CancellationToken ct);
}
