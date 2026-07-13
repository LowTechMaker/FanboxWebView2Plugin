namespace SceneGallery.Plugin.FanboxWebView2.Tests;

public sealed class FanboxWebView2ClientLifecycleTests
{
    [Fact]
    public void Dispose_BeforeInitialization_IsIdempotent()
    {
        var client = CreateClient();

        client.Dispose();
        client.Dispose();
    }

    [Fact]
    public async Task FetchCreatorAsync_AfterDispose_RejectsNewOperation()
    {
        var client = CreateClient();
        client.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => client.FetchCreatorAsync("creator", CancellationToken.None));
    }

    private static FanboxWebView2Client CreateClient()
        => new(
            Path.GetTempPath(),
            new RateLimiter(TimeSpan.Zero),
            _ => { });
}
