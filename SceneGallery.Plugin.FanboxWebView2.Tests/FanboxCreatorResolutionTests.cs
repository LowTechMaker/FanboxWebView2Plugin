namespace SceneGallery.Plugin.FanboxWebView2.Tests;

public sealed class FanboxCreatorResolutionTests
{
    [Fact]
    public void Catalog_MergesLegacyAndFile_PreservingOrderAndIgnoringDuplicateCase()
    {
        using var directory = new FanboxArtworkServiceTests.TestDirectory();
        File.WriteAllText(Path.Combine(directory.Path, "fanbox-authors.txt"), "# comment\nlegacy\nhttps://second.fanbox.cc/\n");
        var catalog = new FanboxCreatorCatalog(directory.Path, () => "Legacy", _ => { });
        Assert.Equal(["Legacy", "second"], catalog.Load());
        catalog.Append("SECOND");
        catalog.Append("third");
        Assert.Equal(["Legacy", "second", "third"], catalog.Load());
    }

    [Fact]
    public async Task Resolution_RetriesThreeTimesAndDoesNotPersistFailedInputs()
    {
        using var directory = new FanboxArtworkServiceTests.TestDirectory();
        var catalog = new FanboxCreatorCatalog(directory.Path, () => null, _ => { });
        var prompts = 0;
        var resolution = new FanboxCreatorResolution(catalog,
            (_, _, _, _) => { prompts++; return Task.FromResult<string?>("creator"); }, _ => { });
        var client = new Client { Result = null };
        Assert.Null(await resolution.RetryAsync(client, new(null, "999"), [], CancellationToken.None));
        Assert.Equal(3, prompts);
        Assert.Equal(3, client.Keys.Count);
        Assert.Empty(catalog.Load());
        Assert.All(client.RetryFlags, flag => Assert.False(flag));
    }

    [Fact]
    public async Task Resolution_PostUrlReplacesRequestedId_AndPersistsOnlySuccess()
    {
        using var directory = new FanboxArtworkServiceTests.TestDirectory();
        var catalog = new FanboxCreatorCatalog(directory.Path, () => null, _ => { });
        var resolution = new FanboxCreatorResolution(catalog,
            (_, _, _, _) => Task.FromResult<string?>("https://actual.fanbox.cc/posts/123"), _ => { });
        var client = new Client();
        Assert.NotNull(await resolution.RetryAsync(client, new(null, "999"), [], CancellationToken.None));
        Assert.Equal(new FanboxPostKey("actual", "123"), Assert.Single(client.Keys));
        Assert.Equal(["actual"], catalog.Load());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("https://invalid.example/")]
    public async Task Resolution_CancelledOrInvalidInput_DoesNotFetch(string? input)
    {
        using var directory = new FanboxArtworkServiceTests.TestDirectory();
        var catalog = new FanboxCreatorCatalog(directory.Path, () => null, _ => { });
        var resolution = new FanboxCreatorResolution(catalog, (_, _, _, _) => Task.FromResult(input), _ => { });
        var client = new Client();
        Assert.Null(await resolution.RetryAsync(client, new(null, "999"), [], CancellationToken.None));
        Assert.Empty(client.Keys);
    }

    private sealed class Client : IFanboxMetadataClient
    {
        internal FanboxPostData? Result = new("123", "actual", "Artist", "Title", null, false, []);
        internal readonly List<FanboxPostKey> Keys = [];
        internal readonly List<bool> RetryFlags = [];
        public Task<FanboxCreatorData?> FetchCreatorAsync(string creatorId, CancellationToken ct) => Task.FromResult<FanboxCreatorData?>(null);
        public Task<FanboxPostData?> FetchPostAsync(FanboxPostKey key, IReadOnlyList<string> candidates, CancellationToken ct, bool retryOnFailure = true)
        { Keys.Add(key); RetryFlags.Add(retryOnFailure); return Task.FromResult(Result); }
    }
}
