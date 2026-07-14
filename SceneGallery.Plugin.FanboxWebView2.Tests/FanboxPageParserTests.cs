namespace SceneGallery.Plugin.FanboxWebView2.Tests;

public sealed class FanboxPageParserTests
{
    [Fact]
    public void DeserializeSnapshot_MapsUnmergedMetaFields()
    {
        const string json = """
            {
              "href": "https://creator.fanbox.cc/posts/123",
              "canonicalUrl": "https://creator.fanbox.cc/posts/123",
              "openGraphUrl": "https://creator.fanbox.cc/posts/123",
              "openGraphTitle": "OG",
              "twitterTitle": "Twitter",
              "documentTitle": "Document",
              "openGraphDescription": "OG description",
              "metaDescription": "Meta description",
              "keywords": "one,two",
              "hydrationJson": "{}",
              "text": "Body"
            }
            """;

        var snapshot = FanboxPageParser.DeserializeSnapshot(json);

        Assert.Equal("OG", snapshot.OpenGraphTitle);
        Assert.Equal("Twitter", snapshot.TwitterTitle);
        Assert.Equal("Document", snapshot.DocumentTitle);
        Assert.Equal("OG description", snapshot.OpenGraphDescription);
        Assert.Equal("Meta description", snapshot.MetaDescription);
    }

    [Fact]
    public void Title_HydrationPresent_WinsOverOgTwitterAndDocument()
    {
        var data = Parse(Snapshot(
            hydrationJson: """{"id":"123","creatorId":"creator","title":"Hydration title"}""",
            openGraphTitle: "OG title",
            twitterTitle: "Twitter title",
            documentTitle: "Document title"));

        Assert.Equal("Hydration title", data.Title);
    }

    [Fact]
    public void Title_HydrationAbsent_UsesOpenGraph()
    {
        var data = Parse(Snapshot(
            openGraphTitle: "OG title",
            twitterTitle: "Twitter title",
            documentTitle: "Document title"));

        Assert.Equal("OG title", data.Title);
    }

    [Fact]
    public void Title_OpenGraphAbsent_UsesTwitter()
    {
        var data = Parse(Snapshot(
            twitterTitle: "Twitter title",
            documentTitle: "Document title"));

        Assert.Equal("Twitter title", data.Title);
    }

    [Fact]
    public void Title_TwitterAbsent_UsesDocument()
    {
        var data = Parse(Snapshot(documentTitle: "Document title"));

        Assert.Equal("Document title", data.Title);
    }

    [Fact]
    public void Title_AllSourcesAbsent_UsesPostId()
    {
        var data = Parse(Snapshot());

        Assert.Equal("123", data.Title);
    }

    [Fact]
    public void Title_WhitespaceOpenGraph_MatchesJavaScriptTruthyBehavior()
    {
        var data = Parse(Snapshot(
            openGraphTitle: "   ",
            twitterTitle: "Twitter title",
            documentTitle: "Document title"));

        Assert.Equal("123", data.Title);
    }

    [Fact]
    public void Description_HydrationPresent_WinsOverOpenGraphAndMeta()
    {
        var data = Parse(Snapshot(
            hydrationJson: """{"id":"123","creatorId":"creator","description":"Hydration &amp; description"}""",
            openGraphDescription: "OG description",
            metaDescription: "Meta description"));

        Assert.Equal("Hydration & description", data.Description);
    }

    [Fact]
    public void Description_HydrationAbsent_UsesOpenGraph()
    {
        var data = Parse(Snapshot(
            openGraphDescription: "OG description",
            metaDescription: "Meta description"));

        Assert.Equal("OG description", data.Description);
    }

    [Fact]
    public void Description_OpenGraphAbsent_UsesMeta()
    {
        var data = Parse(Snapshot(metaDescription: "Meta description"));

        Assert.Equal("Meta description", data.Description);
    }

    [Fact]
    public void Description_WhitespaceOpenGraph_SuppressesMetaLikeJavaScript()
    {
        var data = Parse(Snapshot(
            openGraphDescription: "   ",
            metaDescription: "Meta description"));

        Assert.Null(data.Description);
    }

    [Fact]
    public void Creator_HydrationPresent_WinsOverCanonicalAndOpenGraphUrl()
    {
        var data = Parse(Snapshot(
            hydrationJson: """{"id":"123","creatorId":"hydration","title":"Title"}""",
            canonicalUrl: "https://canonical.fanbox.cc/posts/123",
            openGraphUrl: "https://open-graph.fanbox.cc/posts/123"));

        Assert.Equal("hydration", data.CreatorId);
    }

    [Fact]
    public void Creator_HydrationAbsent_UsesCanonicalUrl()
    {
        var data = Parse(Snapshot(
            canonicalUrl: "https://canonical.fanbox.cc/posts/123",
            openGraphUrl: "https://open-graph.fanbox.cc/posts/123"));

        Assert.Equal("canonical", data.CreatorId);
    }

    [Fact]
    public void Creator_CanonicalAbsent_UsesOpenGraphUrl()
    {
        var data = Parse(Snapshot(
            canonicalUrl: null,
            openGraphUrl: "https://www.fanbox.cc/@open-graph/posts/000123"));

        Assert.Equal("open-graph", data.CreatorId);
    }

    [Fact]
    public void Author_HydrationPresent_WinsOverTitleAndCreatorFallbacks()
    {
        var data = Parse(Snapshot(
            hydrationJson: """{"id":"123","creatorId":"creator","user":{"name":"Hydration author"},"title":"Hydration title"}""",
            openGraphTitle: "Meta title｜Meta author｜pixivFANBOX"));

        Assert.Equal("Hydration author", data.AuthorName);
    }

    [Fact]
    public void Author_HydrationAbsent_UsesTitleThenCreator()
    {
        var fromTitle = Parse(Snapshot(openGraphTitle: "Meta title｜Meta author｜pixivFANBOX"));
        var fromCreator = Parse(Snapshot(openGraphTitle: "Meta title"));

        Assert.Equal("Meta author", fromTitle.AuthorName);
        Assert.Equal("creator", fromCreator.AuthorName);
    }

    [Fact]
    public void Hydration_NestedFallbackFieldsAndLeadingZeroId_AreParsed()
    {
        const string hydration = """
            {
              "props": {
                "items": [
                  {
                    "postId": "000123",
                    "creatorId": "creator",
                    "creatorName": "Fallback author",
                    "body": { "html": "<p>Hello <b>world</b></p>" },
                    "adultContent": true,
                    "tags": [{ "tag": "object-tag" }, "string-tag", null]
                  }
                ]
              }
            }
            """;

        var data = Parse(Snapshot(hydrationJson: hydration, openGraphTitle: "Meta title"));

        Assert.Equal("Fallback author", data.AuthorName);
        Assert.Equal("Hello world", data.Description);
        Assert.True(data.HasAdultContent);
        Assert.Equal(["object-tag", "string-tag"], data.Tags);
    }

    [Fact]
    public void Hydration_MalformedJson_FallsBackToMeta()
    {
        var data = Parse(Snapshot(
            hydrationJson: "{not-json",
            openGraphTitle: "Meta title",
            openGraphDescription: "Meta description"));

        Assert.Equal("Meta title", data.Title);
        Assert.Equal("Meta description", data.Description);
    }

    [Fact]
    public void Hydration_TargetPostAbsent_FallsBackToMeta()
    {
        var data = Parse(Snapshot(
            hydrationJson: """{"body":{"id":"999","creatorId":"other","title":"Wrong post"}}""",
            openGraphTitle: "Meta title"));

        Assert.Equal("Meta title", data.Title);
    }

    [Fact]
    public void Tags_HydrationPresent_WinsOverKeywords()
    {
        var data = Parse(Snapshot(
            hydrationJson: """{"id":"123","creatorId":"creator","title":"Title","tags":["hydration"]}""",
            keywords: "keyword"));

        Assert.Equal(["hydration"], data.Tags);
    }

    [Fact]
    public void Tags_HydrationAbsent_UsesFilteredDistinctKeywords()
    {
        var data = Parse(Snapshot(keywords: "pixivFANBOX, one, ONE, two"));

        Assert.Equal(["one", "two"], data.Tags);
    }

    [Fact]
    public void Adult_HydrationFlag_IsPreserved()
    {
        var data = Parse(Snapshot(
            hydrationJson: """{"id":"123","creatorId":"creator","title":"Title","hasAdultContent":true}"""));

        Assert.True(data.HasAdultContent);
    }

    [Theory]
    [InlineData("R-18")]
    [InlineData("R-18G")]
    [InlineData("成人")]
    public void Adult_BodyMarkers_AreRecognized(string text)
        => Assert.True(Parse(Snapshot(text: text)).HasAdultContent);

    [Fact]
    public void Adult_KeywordMarker_IsRecognized()
        => Assert.True(Parse(Snapshot(keywords: "tag,R-18")).HasAdultContent);

    [Fact]
    public void PostPage_404Href_ReturnsNotFoundFailure()
    {
        var result = FanboxPageParser.ParsePost(Snapshot(href: "https://creator.fanbox.cc/404"), "123");

        Assert.Null(result.Data);
        Assert.Equal(FanboxPageParseFailure.NotFound, result.Failure);
    }

    [Fact]
    public void PostPage_MissingCreator_ReturnsMissingCreatorFailure()
    {
        var result = FanboxPageParser.ParsePost(Snapshot(canonicalUrl: null), "123");

        Assert.Null(result.Data);
        Assert.Equal(FanboxPageParseFailure.MissingCreator, result.Failure);
    }

    [Theory]
    [InlineData("404")]
    [InlineData("not found")]
    [InlineData("削除")]
    [InlineData("非公開")]
    public void PostPage_MissingTitleWithMissingMarker_ReturnsMissingMetadataFailure(string text)
    {
        var result = FanboxPageParser.ParsePost(Snapshot(text: text), "123");

        Assert.Null(result.Data);
        Assert.Equal(FanboxPageParseFailure.MissingMetadata, result.Failure);
    }

    private static FanboxPostData Parse(FanboxPageSnapshot snapshot)
    {
        var result = FanboxPageParser.ParsePost(snapshot, "123");
        Assert.Equal(FanboxPageParseFailure.None, result.Failure);
        return Assert.IsType<FanboxPostData>(result.Data);
    }

    private static FanboxPageSnapshot Snapshot(
        string? href = "https://creator.fanbox.cc/posts/123",
        string? canonicalUrl = "https://creator.fanbox.cc/posts/123",
        string? openGraphUrl = null,
        string? openGraphTitle = null,
        string? twitterTitle = null,
        string? documentTitle = null,
        string? openGraphDescription = null,
        string? metaDescription = null,
        string? keywords = null,
        string? hydrationJson = null,
        string? text = null)
        => new(
            href,
            canonicalUrl,
            openGraphUrl,
            openGraphTitle,
            twitterTitle,
            documentTitle,
            openGraphDescription,
            metaDescription,
            keywords,
            hydrationJson,
            text);
}
