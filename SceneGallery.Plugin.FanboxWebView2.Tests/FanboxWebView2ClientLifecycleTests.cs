using SceneGallery.PluginCore.WebView;

namespace SceneGallery.Plugin.FanboxWebView2.Tests;

public sealed class FanboxWebView2ClientLifecycleTests : IDisposable
{
    private readonly FakePluginContext _context = new();

    public void Dispose() => _context.Dispose();

    [Fact]
    public void Dispose_BeforeInitialization_IsIdempotent_AndReleasesTheLeaseOnce()
    {
        var (client, lease) = CreateClient();

        client.Dispose();
        client.Dispose();

        Assert.Equal(1, lease.DisposeCount);
    }

    [Fact]
    public async Task BeginDispose_CompletesOnlyAfterLeaseRelease()
    {
        var (client, lease) = CreateClient();

        await client.BeginDispose(new DisposalDeadline(TimeSpan.FromSeconds(2)));

        Assert.Equal(1, lease.DisposeCount);
    }

    [Fact]
    public async Task FetchCreatorAsync_AfterDispose_RejectsNewOperation()
    {
        var (client, _) = CreateClient();
        client.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => client.FetchCreatorAsync("creator", CancellationToken.None));
    }

    [Fact]
    public void Client_NamesTheLeasedProfileFolder_AndKeepsTheHostWindowTitle()
    {
        // The user data folder comes from the host lease, never from the plugin's own storage directory.
        var (client, lease) = CreateClient();
        Assert.StartsWith(Path.GetTempPath(), lease.UserDataFolder, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_context.StorageDirectory, lease.UserDataFolder, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Fanbox - Complete login or challenge", FanboxWebView2Client.WindowTitle);
        client.Dispose();
    }

    private (FanboxWebView2Client Client, FakePluginContext.FakeLease Lease) CreateClient()
    {
        var lease = new FakePluginContext.FakeLease(Path.Combine(Path.GetTempPath(), "FanboxTests", "client-" + Guid.NewGuid().ToString("N")));
        var page = new WebViewPage(lease.UserDataFolder, "Fanbox", FanboxWebView2Client.WindowTitle, _ => { });
        return (new FanboxWebView2Client(page, lease, new RateLimiter(TimeSpan.Zero), _ => { }), lease);
    }
}
