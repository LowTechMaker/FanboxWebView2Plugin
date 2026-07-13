namespace SceneGallery.Plugin.FanboxWebView2.Tests;

public sealed class FanboxAuthorSettingsTests
{
    [Fact]
    public void ParseCreatorIds_AcceptsUrlsBareIdsAndDeduplicatesIgnoringCase()
    {
        var result = FanboxAuthorSettings.ParseCreatorIds(
            "artist, https://ARTIST.fanbox.cc/, https://fanbox.cc/@second; @third");

        Assert.Equal(["artist", "second", "third"], result);
    }

    [Fact]
    public void ParseCreatorIdsFromLines_RemovesCommentsAndKeepsOrder()
    {
        var result = FanboxAuthorSettings.ParseCreatorIdsFromLines([
            "first # primary",
            "https://second.fanbox.cc/posts/1",
            "FIRST",
        ]);

        Assert.Equal(["first", "second"], result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not/a/creator")]
    public void ParseCreatorIds_InvalidInput_ReturnsEmpty(string? value)
        => Assert.Empty(FanboxAuthorSettings.ParseCreatorIds(value));
}
