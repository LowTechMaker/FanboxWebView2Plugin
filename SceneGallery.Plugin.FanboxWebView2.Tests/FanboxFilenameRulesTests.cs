namespace SceneGallery.Plugin.FanboxWebView2.Tests;

public sealed class FanboxFilenameRulesTests
{
    [Theory]
    [InlineData("https://artist.fanbox.cc/posts/00123", "artist:123")]
    [InlineData("https://fanbox.cc/@Artist_2/posts/456", "Artist_2:456")]
    public void TryParseUrl_ReturnsStableCreatorPostId(string url, string expectedId)
        => Assert.Equal(expectedId, FanboxFilenameRules.TryParseUrl(url)?.Id);

    [Theory]
    [InlineData("fanbox_000123_title.jpg", "123")]
    [InlineData("000456_03.png", "456")]
    public void TryParseFile_RecognizesKnownNamingRules(string fileName, string expectedId)
        => Assert.Equal(expectedId, FanboxFilenameRules.TryParseFile(fileName)?.Id);

    [Fact]
    public void TryParseArtworkFolder_ReadsTrailingPostId()
        => Assert.Equal("789", FanboxFilenameRules.TryParseArtworkFolder("Artist (000789)")?.Id);

    [Theory]
    [InlineData("Artist (creator-id)", "creator-id")]
    [InlineData("https://fanbox.cc/@AnotherCreator", "AnotherCreator")]
    public void TryParseAuthorFolder_ExtractsCreatorId(string folderName, string expectedId)
        => Assert.Equal(expectedId, FanboxFilenameRules.TryParseAuthorFolder(folderName)?.Key.Id);
}
