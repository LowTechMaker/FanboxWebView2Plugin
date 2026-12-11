using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.FanboxWebView2.Tests;

/// <summary>
/// Sign in / Sign out actions and the SDK 2.1 account status, offline: the browser profile is a
/// <see cref="FakeAccountSession"/>, so nothing here starts WebView2, reads a real cookie or calls Fanbox.
/// </summary>
public sealed class FanboxAccountTests
{
    /// <summary>Synthetic stand-in for a secret; never a real cookie. It must not reach the log in any form.</summary>
    private const string Secret = "424242_SYNTHETIC-NOT-A-COOKIE";

    [Fact]
    public async Task Actions_AreRegisteredWithDescriptionsThatSayTheSignInIsSharedWithPixiv()
    {
        using var context = new FakePluginContext();
        var sessions = 0;
        await using var plugin = Plugin(_ => { sessions++; return Task.FromResult<IFanboxAccountSession?>(new FakeAccountSession()); });

        await plugin.InitializeAsync(context, CancellationToken.None);

        var signIn = context.Actions.Single(action => action.Key == "signIn");
        var signOut = context.Actions.Single(action => action.Key == "signOut");
        Assert.Equal(("Sign in to Fanbox", "Sign in"), (signIn.Label, signIn.ButtonText));
        Assert.Equal(("Sign out of Fanbox", "Sign out"), (signOut.Label, signOut.ButtonText));
        Assert.Equal(FanboxAccount.SignInDescription, signIn.Description);
        Assert.Equal(FanboxAccount.SignOutDescription, signOut.Description);
        foreach (var action in new[] { signIn, signOut })
        {
            Assert.Contains("Pixiv plugin", action.Description, StringComparison.Ordinal);
            Assert.Contains("pixiv-account", action.Description, StringComparison.Ordinal);
            Assert.Contains("\"Separate sign-in\"", action.Description, StringComparison.Ordinal);
        }
        Assert.Contains("signs the Pixiv plugin out too", signOut.Description, StringComparison.Ordinal);
        // Registering the actions and the status starts nothing.
        Assert.Equal(0, sessions);
        Assert.Empty(context.Browser.AcquiredSlots);
    }

    [Fact]
    public async Task SignIn_AlreadySignedIn_ReturnsWithoutAWindow()
    {
        using var context = new FakePluginContext();
        var session = new FakeAccountSession { SignedIn = true };
        await using var plugin = await InitializedAsync(context, session);

        await context.Actions.Single(action => action.Key == "signIn").RunAsync(CancellationToken.None);

        Assert.Empty(session.Shown);
        Assert.Equal(0, session.Hidden);
        Assert.Equal(1, session.HasSessionCalls);
        Assert.Equal(0, session.ActiveOperations);
        Assert.Contains("Fanbox: already signed in.", context.Log.Messages);
    }

    [Fact]
    public async Task SignIn_NotSignedIn_ShowsTheLoginPage_PollsEveryTwoSeconds_ThenHidesTheWindow()
    {
        var log = new List<string>();
        var session = new FakeAccountSession();
        var delays = new List<TimeSpan>();
        var account = new FanboxAccount(_ => Task.FromResult<IFanboxAccountSession?>(session), NewDrain(), CancellationToken.None, log.Add,
            delay: (interval, _) =>
            {
                delays.Add(interval);
                if (delays.Count == 3) session.SignedIn = true; // the user finishes on the third look
                return Task.CompletedTask;
            });

        Assert.True(await account.SignInCoreAsync(CancellationToken.None));

        Assert.Equal([FanboxAccount.LoginUrl], session.Shown);
        Assert.Equal("https://www.fanbox.cc/login?return_to=https%3A%2F%2Fwww.fanbox.cc%2F", FanboxAccount.LoginUrl);
        Assert.Equal(1, session.Hidden);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)], delays);
        Assert.Equal(0, session.ActiveOperations);
        Assert.Contains("Fanbox: sign-in detected.", log);
    }

    [Fact]
    public async Task SignIn_UserNeverSignsIn_TimesOut_HidesTheWindowAndReportsFalse()
    {
        var log = new List<string>();
        var session = new FakeAccountSession();
        var account = new FanboxAccount(_ => Task.FromResult<IFanboxAccountSession?>(session), NewDrain(), CancellationToken.None, log.Add,
            delay: (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct), userTimeout: TimeSpan.FromMilliseconds(50));

        Assert.False(await account.SignInCoreAsync(CancellationToken.None));

        Assert.Equal(1, session.Hidden);
        Assert.Equal(0, session.ActiveOperations);
        Assert.Contains("Fanbox: no sign-in was detected before the window timed out.", log);
        Assert.Equal(TimeSpan.FromMinutes(5), FanboxAccount.UserTimeout);
    }

    [Fact]
    public async Task SignIn_PluginStopping_CancelsTheWait_HidesTheWindow_AndTheActionDoesNotFail()
    {
        using var context = new FakePluginContext();
        var session = new FakeAccountSession();
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnShow = () => shown.TrySetResult();
        await using var plugin = await InitializedAsync(context, session);

        var running = context.Actions.Single(action => action.Key == "signIn").RunAsync(CancellationToken.None);
        await shown.Task.WaitAsync(TimeSpan.FromSeconds(10));
        context.Stop();
        await running.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, session.Hidden);
        Assert.Equal(0, session.ActiveOperations);
    }

    [Fact]
    public async Task SignIn_WithoutWebView2_TellsTheUser()
    {
        using var context = new FakePluginContext();
        await using var plugin = Plugin(_ => Task.FromResult<IFanboxAccountSession?>(null));
        await plugin.InitializeAsync(context, CancellationToken.None);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => context.Actions.Single(action => action.Key == "signIn").RunAsync(CancellationToken.None));
        Assert.Contains("WebView2", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SignOut_SharedProfile_DeletesCookiesOnly()
    {
        using var context = new FakePluginContext();
        var session = new FakeAccountSession { IsShared = true, SignedIn = true };
        await using var plugin = await InitializedAsync(context, session);

        await context.Actions.Single(action => action.Key == "signOut").RunAsync(CancellationToken.None);

        Assert.Equal(1, session.CookiesDeleted);
        Assert.Equal(0, session.BrowsingDataCleared);
        Assert.Empty(session.Shown);
        Assert.Equal(0, session.ActiveOperations);
        Assert.Contains("Fanbox: signed out (the profile is shared, so the Pixiv plugin is signed out too).", context.Log.Messages);
    }

    [Fact]
    public async Task SignOut_SeparateProfile_ClearsBrowsingData()
    {
        using var context = new FakePluginContext();
        var session = new FakeAccountSession { IsShared = false, SignedIn = true };
        await using var plugin = await InitializedAsync(context, session);

        await context.Actions.Single(action => action.Key == "signOut").RunAsync(CancellationToken.None);

        Assert.Equal(0, session.CookiesDeleted);
        Assert.Equal(1, session.BrowsingDataCleared);
        Assert.Equal(0, session.ActiveOperations);
        Assert.Contains("Fanbox: signed out.", context.Log.Messages);
    }

    [Fact]
    public async Task Status_IsRegisteredForSlotAccount_AndReportsSignedIn()
    {
        using var context = new FakePluginContext();
        var session = new FakeAccountSession { SignedIn = true };
        await using var plugin = await InitializedAsync(context, session);

        var status = await Status(context).GetStatusAsync(CancellationToken.None);

        Assert.Equal("account", Status(context).Slot);
        Assert.Equal(new AccountStatus(AccountSignInState.SignedIn, null), status);
        // A status check never shows a window.
        Assert.Empty(session.Shown);
        Assert.Equal(0, session.ActiveOperations);
    }

    [Fact]
    public async Task Status_ReportsSignedOut()
    {
        using var context = new FakePluginContext();
        var session = new FakeAccountSession { SignedIn = false };
        await using var plugin = await InitializedAsync(context, session);

        Assert.Equal(new AccountStatus(AccountSignInState.SignedOut), await Status(context).GetStatusAsync(CancellationToken.None));
        Assert.Empty(session.Shown);
    }

    [Fact]
    public async Task Status_IsUnknown_WhenWebView2IsMissing()
    {
        using var context = new FakePluginContext();
        await using var plugin = Plugin(_ => Task.FromResult<IFanboxAccountSession?>(null));
        await plugin.InitializeAsync(context, CancellationToken.None);

        Assert.Equal(AccountSignInState.Unknown, (await Status(context).GetStatusAsync(CancellationToken.None)).State);
    }

    [Fact]
    public async Task Status_IsUnknown_OnError_AndLogsOnlyTheExceptionType()
    {
        using var context = new FakePluginContext();
        var session = new FakeAccountSession
        {
            HasSession = _ => Task.FromException<bool>(new InvalidOperationException("cookie FANBOXSESSID=" + Secret)),
        };
        await using var plugin = await InitializedAsync(context, session);

        var status = await Status(context).GetStatusAsync(CancellationToken.None);

        Assert.Equal(new AccountStatus(AccountSignInState.Unknown), status);
        Assert.Contains("Fanbox account status check failed: InvalidOperationException", context.Log.Messages);
        AssertNoSecretLogged(context.Log.Messages);
    }

    [Fact]
    public async Task Status_IsUnknown_WhenTheSessionCannotBeCreated()
    {
        using var context = new FakePluginContext();
        await using var plugin = Plugin(_ => Task.FromException<IFanboxAccountSession?>(new IOException(Secret)));
        await plugin.InitializeAsync(context, CancellationToken.None);

        Assert.Equal(AccountSignInState.Unknown, (await Status(context).GetStatusAsync(CancellationToken.None)).State);
        AssertNoSecretLogged(context.Log.Messages);
    }

    [Fact]
    public async Task Status_CallerCancellation_IsHonoured()
    {
        using var context = new FakePluginContext();
        await using var plugin = await InitializedAsync(context, new FakeAccountSession { SignedIn = true });
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Status(context).GetStatusAsync(cancelled.Token));
    }

    [Fact]
    public async Task Status_IsUnknown_WhenThePluginIsStoppingOrDisposed()
    {
        using var context = new FakePluginContext();
        var plugin = await InitializedAsync(context, new FakeAccountSession { SignedIn = true });
        var status = Status(context);

        context.Stop();
        Assert.Equal(AccountSignInState.Unknown, (await status.GetStatusAsync(CancellationToken.None)).State);

        await plugin.DisposeAsync();
        Assert.Equal(AccountSignInState.Unknown, (await status.GetStatusAsync(CancellationToken.None)).State);
    }

    [Fact]
    public async Task WithoutAnAccountSeam_TheTestPluginReportsUnknownAndStartsNoBrowser()
    {
        using var context = new FakePluginContext();
        await using var plugin = new FanboxPlugin(new FanboxArtworkServiceTests.FakeMetadataClient());
        await plugin.InitializeAsync(context, CancellationToken.None);

        Assert.Equal(AccountSignInState.Unknown, (await Status(context).GetStatusAsync(CancellationToken.None)).State);
        Assert.Empty(context.Browser.AcquiredSlots);
    }

    [Fact]
    public async Task NoCookieValueOrFragmentReachesTheLog_AcrossSignInStatusAndSignOut()
    {
        using var context = new FakePluginContext();
        var signedIn = false;
        var session = new FakeAccountSession
        {
            // Every answer is a yes/no; a failing look carries the secret in its message, as a careless browser error might.
            HasSession = _ => signedIn ? Task.FromResult(true) : Task.FromException<bool>(new HttpRequestException(Secret)),
        };
        await using var plugin = await InitializedAsync(context, session);

        await Status(context).GetStatusAsync(CancellationToken.None);
        signedIn = true;
        await context.Actions.Single(action => action.Key == "signIn").RunAsync(CancellationToken.None);
        await Status(context).GetStatusAsync(CancellationToken.None);
        await context.Actions.Single(action => action.Key == "signOut").RunAsync(CancellationToken.None);

        Assert.NotEmpty(context.Log.Messages);
        AssertNoSecretLogged(context.Log.Messages);
    }

    [Theory]
    [InlineData("1_x", true)]
    [InlineData("424242_SYNTHETIC", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("SYNTHETIC", false)]
    [InlineData("_SYNTHETIC", false)]
    [InlineData("424242_", false)]
    [InlineData("42a42_SYNTHETIC", false)]
    [InlineData("SYNTHETIC_424242", false)]
    public void SessionCookieShape_OnlyAccountIdUnderscoreSecretCountsAsSignedIn(string? value, bool expected)
    {
        // Synthetic values only; the rule is the assumed FANBOXSESSID shape (see HANDOFF, unverified).
        Assert.Equal("FANBOXSESSID", FanboxWebView2Client.SessionCookie);
        Assert.Equal(expected, FanboxWebView2Client.IsSignedInSessionValue(value));
    }

    private static void AssertNoSecretLogged(IEnumerable<string> messages)
    {
        foreach (var message in messages)
        {
            Assert.DoesNotContain(Secret, message, StringComparison.Ordinal);
            Assert.DoesNotContain("SYNTHETIC-NOT-A-COOKIE", message, StringComparison.Ordinal);
            Assert.DoesNotContain("424242", message, StringComparison.Ordinal);
        }
    }

    private static FanboxPlugin Plugin(Func<CancellationToken, Task<IFanboxAccountSession?>> session)
        => new(new FanboxArtworkServiceTests.FakeMetadataClient(), session);

    private static async Task<FanboxPlugin> InitializedAsync(FakePluginContext context, FakeAccountSession session)
    {
        var plugin = Plugin(_ => Task.FromResult<IFanboxAccountSession?>(session));
        await plugin.InitializeAsync(context, CancellationToken.None);
        return plugin;
    }

    private static IAccountStatus Status(FakePluginContext context)
        => Assert.Single(context.Registered.OfType<IAccountStatus>());

    private static PluginOperationDrain NewDrain()
        => new("test", TimeSpan.FromSeconds(1), () => { }, _ => Task.CompletedTask, () => { }, _ => { });

    internal sealed class FakeAccountSession : IFanboxAccountSession
    {
        private int _activeOperations;

        public bool IsShared { get; init; } = true;

        public volatile bool SignedIn;

        public Func<CancellationToken, Task<bool>>? HasSession { get; init; }

        public Action? OnShow { get; set; }

        public int HasSessionCalls;
        public int Hidden;
        public int CookiesDeleted;
        public int BrowsingDataCleared;
        public List<string> Shown { get; } = [];

        public int ActiveOperations => Volatile.Read(ref _activeOperations);

        public Task<bool> HasSessionAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref HasSessionCalls);
            return HasSession?.Invoke(ct) ?? Task.FromResult(SignedIn);
        }

        public void BeginOperation() => Interlocked.Increment(ref _activeOperations);

        public void EndOperation() => Interlocked.Decrement(ref _activeOperations);

        public Task ShowLoginWindowAsync(string url)
        {
            lock (Shown) Shown.Add(url);
            OnShow?.Invoke();
            return Task.CompletedTask;
        }

        public Task HideLoginWindowAsync()
        {
            Interlocked.Increment(ref Hidden);
            return Task.CompletedTask;
        }

        public Task DeleteCookiesAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref CookiesDeleted);
            SignedIn = false;
            return Task.CompletedTask;
        }

        public Task ClearBrowsingDataAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref BrowsingDataCleared);
            SignedIn = false;
            return Task.CompletedTask;
        }
    }
}
