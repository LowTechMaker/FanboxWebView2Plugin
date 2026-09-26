using SceneGallery.PluginCommon;

namespace SceneGallery.Plugin.FanboxWebView2.Tests;

/// <summary>
/// Locks the outbound pacing policy. Every fetch this plugin makes is a full
/// page load against FANBOX, and the library walk that drives it has no natural
/// pause of its own, so the floor has to be asserted rather than assumed.
/// </summary>
public sealed class FanboxRequestPacingTests
{
    [Fact]
    public void FetchesAreSpacedByAtLeastASecond()
        => Assert.True(
            FanboxNavigator.MinRequestInterval >= TimeSpan.FromSeconds(1),
            $"outbound fetches would run at {1 / FanboxNavigator.MinRequestInterval.TotalSeconds:0.#}/s");

    [Fact]
    public void ThePatternIsNotPerfectlyRegular()
        => Assert.True(FanboxNavigator.MaxJitter > TimeSpan.Zero);

    [Fact]
    public async Task TheLimiterActuallyDelaysTheSecondCall()
    {
        // Guards the wiring rather than the policy: a limiter that never waits
        // would satisfy the constants above and still hammer the service.
        var limiter = new RateLimiter(TimeSpan.FromMilliseconds(200));
        var started = DateTime.UtcNow;

        (await limiter.AcquireAsync(CancellationToken.None)).Dispose();
        (await limiter.AcquireAsync(CancellationToken.None)).Dispose();

        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromMilliseconds(150));
    }

    [Fact]
    public async Task TheFirstCallIsNotDelayed()
    {
        var limiter = new RateLimiter(TimeSpan.FromSeconds(5));
        var started = DateTime.UtcNow;

        (await limiter.AcquireAsync(CancellationToken.None)).Dispose();

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1));
    }
}
