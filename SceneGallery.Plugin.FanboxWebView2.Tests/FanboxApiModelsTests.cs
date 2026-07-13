namespace SceneGallery.Plugin.FanboxWebView2.Tests;

public sealed class FanboxApiModelsTests
{
    [Fact]
    public void ParseCreator_UsesBodyValuesAndFallbacks()
    {
        var parsed = FanboxApiModels.ParseCreator(
            """{"body":{"creatorId":"creator","user":{"name":"Artist"}}}""",
            "fallback");
        var fallback = FanboxApiModels.ParseCreator(
            """{"body":{}}""",
            "fallback");

        Assert.Equal(new FanboxCreatorData("creator", "Artist"), parsed);
        Assert.Equal(new FanboxCreatorData("fallback", "fallback"), fallback);
    }

    [Fact]
    public void ParsePost_MapsMetadataAndStripsDescriptionHtml()
    {
        const string json = """
            {
              "body": {
                "id": 42,
                "creatorId": "creator",
                "user": { "displayName": "Artist" },
                "title": "Title",
                "body": { "html": "<p>Hello <b>world</b></p>" },
                "hasAdultContent": true,
                "tags": ["one", { "name": "two" }, null]
              }
            }
            """;

        var result = FanboxApiModels.ParsePost(json, "fallback-post", "fallback-creator");

        Assert.NotNull(result);
        Assert.Equal("42", result.PostId);
        Assert.Equal("creator", result.CreatorId);
        Assert.Equal("Artist", result.AuthorName);
        Assert.Equal("Title", result.Title);
        Assert.Equal("Hello world", result.Description);
        Assert.True(result.HasAdultContent);
        Assert.Equal(["one", "two"], result.Tags);
    }

    [Theory]
    [InlineData("{\"error\":true,\"body\":{}}")]
    [InlineData("{\"body\":{}}")]
    public void ParsePost_ErrorOrMissingCreator_ReturnsNull(string json)
        => Assert.Null(FanboxApiModels.ParsePost(json, "123", null));
}
