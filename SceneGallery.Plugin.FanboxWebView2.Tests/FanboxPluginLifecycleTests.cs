using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.FanboxWebView2.Tests;

public sealed class FanboxPluginLifecycleTests
{
    [Fact]
    public async Task Initialize_RegistersArtworkAuthorAndAccountCapabilities_AndAllActions()
    {
        using var context = new FakePluginContext();
        await using var plugin = new FanboxPlugin(new FanboxArtworkServiceTests.FakeMetadataClient());

        await plugin.InitializeAsync(context, CancellationToken.None);

        Assert.Equal([typeof(IArtworkSource), typeof(IAuthorSource), typeof(IAccountStatus)], context.RegisteredAs);
        Assert.Same(plugin, context.Registered[0]);
        Assert.Same(plugin, context.Registered[1]);
        Assert.All(context.Registered.Take(2).Cast<IProviderCapability>(), capability => Assert.Equal("fanbox", capability.ProviderId));
        Assert.Equal("account", Assert.IsAssignableFrom<IAccountStatus>(context.Registered[2]).Slot);
        Assert.Equal(["openAuthorList", "clearCache", "signIn", "signOut"], context.Actions.Select(action => action.Key));
        Assert.Equal([FanboxSettings.DestinationFolderKey], context.Settings.Definitions.Select(definition => definition.Key));
        Assert.Empty(context.Browser.AcquiredSlots);
    }

    [Fact]
    public async Task Initialize_DoesNotStartTheBrowserOrAcquireAProfile()
    {
        using var context = new FakePluginContext();
        await using var plugin = new FanboxPlugin();

        await plugin.InitializeAsync(context, CancellationToken.None);

        // The profile lease is an await and the browser is not needed for cached posts: both wait for the first fetch.
        Assert.Empty(context.Browser.AcquiredSlots);
        Assert.Empty(context.Browser.Leases);
    }

    [Fact]
    public async Task BeforeInitialize_FetchReportsFailedAndAuthorIsNull()
    {
        await using var plugin = new FanboxPlugin(new FanboxArtworkServiceTests.FakeMetadataClient());

        Assert.Equal(ArtworkFetchResult.Failed,
            await plugin.FetchAsync(new ArtworkId("fanbox", "actual:123"), new ArtworkFetchOptions(), CancellationToken.None));
        Assert.Null(await ((IAuthorSource)plugin).GetAuthorAsync(new AuthorKey("fanbox", "creator"), false, CancellationToken.None));
        Assert.Equal(new ImportDestination("Fanbox", false), plugin.Destination);
    }

    [Fact]
    public async Task AfterDispose_FetchAndAuthorLookupAreRejected_AndDisposeIsIdempotent()
    {
        using var context = new FakePluginContext();
        var plugin = new FanboxPlugin(new FanboxArtworkServiceTests.FakeMetadataClient());
        await plugin.InitializeAsync(context, CancellationToken.None);

        await plugin.DisposeAsync();
        await plugin.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            plugin.FetchAsync(new ArtworkId("fanbox", "actual:123"), new ArtworkFetchOptions(), CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            ((IAuthorSource)plugin).GetAuthorAsync(new AuthorKey("fanbox", "creator"), false, CancellationToken.None));
    }

    [Fact]
    public async Task OpenAuthorListAction_CreatesTheListFileAndOpensItThroughTheHost()
    {
        using var context = new FakePluginContext();
        await using var plugin = new FanboxPlugin(new FanboxArtworkServiceTests.FakeMetadataClient());
        await plugin.InitializeAsync(context, CancellationToken.None);

        await context.Actions.Single(action => action.Key == "openAuthorList").RunAsync(CancellationToken.None);

        var opened = Assert.Single(context.User.Opened);
        Assert.Equal(context.StorageDirectory, Path.GetDirectoryName(opened));
        Assert.True(File.Exists(opened));
    }

    [Fact]
    public async Task ClearCacheAction_RemovesCachedPosts_SoTheNextFetchAsksAgain()
    {
        using var context = new FakePluginContext();
        var client = new FanboxArtworkServiceTests.FakeMetadataClient();
        await using var plugin = new FanboxPlugin(client);
        await plugin.InitializeAsync(context, CancellationToken.None);
        var id = new ArtworkId("fanbox", "actual:123");
        await plugin.FetchAsync(id, new ArtworkFetchOptions(PersistLocally: true), CancellationToken.None);
        await plugin.FetchAsync(id, new ArtworkFetchOptions(PersistLocally: true), CancellationToken.None);
        Assert.Equal(1, client.PostCalls);

        await context.Actions.Single(action => action.Key == "clearCache").RunAsync(CancellationToken.None);
        await plugin.FetchAsync(id, new ArtworkFetchOptions(PersistLocally: true), CancellationToken.None);

        Assert.Equal(2, client.PostCalls);
    }

    [Fact]
    public async Task ParsingAndUrls_MatchTheOneXBehavior()
    {
        using var context = new FakePluginContext();
        await using var plugin = new FanboxPlugin(new FanboxArtworkServiceTests.FakeMetadataClient());
        await plugin.InitializeAsync(context, CancellationToken.None);
        var artwork = (IArtworkSource)plugin;
        var author = (IAuthorSource)plugin;

        Assert.Equal("https://creator.fanbox.cc/", author.GetProfileUrl(new AuthorKey("fanbox", "creator")));
        Assert.Equal("https://www.fanbox.cc/", artwork.GetArtworkUrl(new ArtworkId("fanbox", "unknown")));
        Assert.Equal(FanboxFilenameRules.TryParseFile("10183170_6.png"), artwork.TryParseFilename("10183170_6.png"));
        Assert.Null(artwork.TryParseUrl("https://example.com/"));
    }
}
