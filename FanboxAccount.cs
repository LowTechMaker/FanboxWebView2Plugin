using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.FanboxWebView2;

/// <summary>
/// The Sign in / Sign out actions and the <see cref="IAccountStatus"/> of browser profile slot
/// <c>account</c>. Every call runs as a producer of the plugin's operation drain with the caller's
/// token linked to the plugin shutdown token (which <see cref="IPluginContext.Stopping"/> cancels).
/// Signed in means the profile holds a Fanbox session cookie; the cookie is only checked inside the
/// browser adapter, so nothing here (and nothing logged) carries its value or an account id.
/// </summary>
internal sealed class FanboxAccount : IAccountStatus
{
    internal const string SignInActionKey = "signIn";
    internal const string SignOutActionKey = "signOut";

    /// <summary>
    /// Fanbox's own login page, returning to the Fanbox top page. Fanbox signs in with a pixiv account.
    /// Unverified against the live site; nothing in this plugin navigated to a login page before.
    /// </summary>
    internal const string LoginUrl = "https://www.fanbox.cc/login?return_to=https%3A%2F%2Fwww.fanbox.cc%2F";

    internal const string SignInLabel = "Sign in to Fanbox";
    internal const string SignInDescription =
        "Opens the Fanbox login window; sign in yourself (Fanbox uses your pixiv account) and it closes when " +
        "Fanbox is ready. By default this sign-in is shared with the Pixiv plugin (browser profile pixiv-account), " +
        "unless \"Separate sign-in\" is on in Settings.";

    internal const string SignOutLabel = "Sign out of Fanbox";
    internal const string SignOutDescription =
        "Removes the Fanbox sign-in. By default it is shared with the Pixiv plugin (browser profile pixiv-account), " +
        "so this signs the Pixiv plugin out too unless \"Separate sign-in\" is on in Settings.";

    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan UserTimeout = TimeSpan.FromMinutes(5);

    private static readonly AccountStatus Unknown = new(AccountSignInState.Unknown);

    private readonly Func<CancellationToken, Task<IFanboxAccountSession?>> _getSession;
    private readonly PluginOperationDrain _drain;
    private readonly CancellationToken _shutdown;
    private readonly Action<string> _log;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly TimeSpan _userTimeout;

    /// <param name="getSession">The plugin's browser session for slot <c>account</c>; null when the WebView2 runtime is missing.</param>
    /// <param name="shutdown">The plugin shutdown token, linked to <see cref="IPluginContext.Stopping"/>.</param>
    internal FanboxAccount(
        Func<CancellationToken, Task<IFanboxAccountSession?>> getSession,
        PluginOperationDrain drain,
        CancellationToken shutdown,
        Action<string> log,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TimeSpan? userTimeout = null)
    {
        _getSession = getSession;
        _drain = drain;
        _shutdown = shutdown;
        _log = log;
        _delay = delay ?? Task.Delay;
        _userTimeout = userTimeout ?? UserTimeout;
    }

    public string Slot => FanboxPlugin.ProfileSlot;

    /// <summary>
    /// Reads the cookie jar of the hidden page; never shows a window or navigates. Unknown when the
    /// WebView2 runtime is missing, the plugin is shutting down, or anything fails; throws only when
    /// the caller's own token was cancelled. No display name: no Fanbox request the plugin already
    /// makes returns the signed-in account, and a status check must not start one.
    /// </summary>
    public async Task<AccountStatus> GetStatusAsync(CancellationToken ct)
    {
        try
        {
            return await _drain.RunProducerAsync(async () =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown);
                var session = await _getSession(linked.Token).ConfigureAwait(false);
                if (session is null) return Unknown;
                return await session.HasSessionAsync(linked.Token).ConfigureAwait(false)
                    ? new AccountStatus(AccountSignInState.SignedIn)
                    : new AccountStatus(AccountSignInState.SignedOut);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return Unknown;
        }
        catch (Exception ex)
        {
            // Type only: a WebView error must not carry anything from the profile into the log.
            _log($"Fanbox account status check failed: {ex.GetType().Name}");
            return Unknown;
        }
    }

    /// <summary>
    /// The Sign in action. Already signed in: returns at once without a window. Otherwise shows the
    /// Fanbox login page and checks every <see cref="PollInterval"/> for a session, for at most
    /// <see cref="UserTimeout"/>, then hides the window. Throws when the WebView2 runtime is missing,
    /// so the host tells the user.
    /// </summary>
    internal Task SignInAsync(CancellationToken ct) => RunActionAsync(SignInCoreAsync, ct);

    /// <summary>
    /// The Sign out action. On a shared profile only the cookies go (that signs the Pixiv plugin out
    /// too); on Fanbox's own profile all browsing data is cleared.
    /// </summary>
    internal Task SignOutAsync(CancellationToken ct) => RunActionAsync(SignOutCoreAsync, ct);

    internal async Task<bool> SignInCoreAsync(CancellationToken ct)
    {
        var session = await GetRequiredSessionAsync("Signing in to Fanbox", ct).ConfigureAwait(false);
        session.BeginOperation();
        try
        {
            if (await session.HasSessionAsync(ct).ConfigureAwait(false))
            {
                _log("Fanbox: already signed in.");
                return true;
            }

            await session.ShowLoginWindowAsync(LoginUrl).ConfigureAwait(false);
            try
            {
                var signedIn = await PollAsync(session, ct).ConfigureAwait(false);
                _log(signedIn ? "Fanbox: sign-in detected." : "Fanbox: no sign-in was detected before the window timed out.");
                return signedIn;
            }
            finally
            {
                await session.HideLoginWindowAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            session.EndOperation();
        }
    }

    internal async Task<bool> SignOutCoreAsync(CancellationToken ct)
    {
        var session = await GetRequiredSessionAsync("Signing out of Fanbox", ct).ConfigureAwait(false);
        var shared = session.IsShared;
        session.BeginOperation();
        try
        {
            if (shared)
                await session.DeleteCookiesAsync(ct).ConfigureAwait(false);
            else
                await session.ClearBrowsingDataAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            session.EndOperation();
        }
        _log(shared
            ? "Fanbox: signed out (the profile is shared, so the Pixiv plugin is signed out too)."
            : "Fanbox: signed out.");
        return true;
    }

    /// <summary>
    /// Runs an action as a drain producer, linked to shutdown. Cancellation and shutdown are expected,
    /// not failures; anything else (e.g. no WebView2 runtime) reaches the host, which shows it.
    /// </summary>
    private async Task RunActionAsync(Func<CancellationToken, Task<bool>> action, CancellationToken ct)
    {
        try
        {
            await _drain.RunProducerAsync(async () =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown);
                return await action(linked.Token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private async Task<IFanboxAccountSession> GetRequiredSessionAsync(string what, CancellationToken ct)
        => await _getSession(ct).ConfigureAwait(false)
           ?? throw new InvalidOperationException($"{what} needs the Microsoft Edge WebView2 runtime, which is not installed.");

    /// <summary>Asks for a session every <see cref="PollInterval"/> until there is one or the user's time is up.</summary>
    private async Task<bool> PollAsync(IFanboxAccountSession session, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_userTimeout);
        try
        {
            while (true)
            {
                await _delay(PollInterval, timeout.Token).ConfigureAwait(false);
                if (await session.HasSessionAsync(timeout.Token).ConfigureAwait(false))
                    return true;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
