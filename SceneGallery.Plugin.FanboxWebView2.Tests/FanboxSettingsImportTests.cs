using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.FanboxWebView2.Tests;

public sealed class FanboxSettingsImportTests
{
    private const string LegacyJson = """{"destinationFolderName":"MyFanbox","authorUrls":"https://creator.fanbox.cc/"}""";

    [Fact]
    public async Task LegacyDestinationFolder_IsImportedOnce_AndTheOldFileIsNotRewritten()
    {
        using var context = new FakePluginContext();
        var legacyPath = Path.Combine(context.StorageDirectory, FanboxSettings.LegacyFileName);
        await File.WriteAllTextAsync(legacyPath, LegacyJson);
        var before = (File.GetLastWriteTimeUtc(legacyPath), new FileInfo(legacyPath).Length);
        await using var plugin = new FanboxPlugin(new FanboxArtworkServiceTests.FakeMetadataClient());

        await plugin.InitializeAsync(context, CancellationToken.None);

        Assert.Equal("MyFanbox", context.Settings.Get(FanboxSettings.DestinationFolderKey));
        Assert.Equal(new ImportDestination("MyFanbox", false), plugin.Destination);
        Assert.Equal(LegacyJson, await File.ReadAllTextAsync(legacyPath));
        Assert.Equal(before, (File.GetLastWriteTimeUtc(legacyPath), new FileInfo(legacyPath).Length));
        Assert.Equal(1, context.Settings.LegacyReads);
    }

    [Fact]
    public async Task SecondInitialization_DoesNotOverwriteWhatTheUserChangedInTheHost()
    {
        using var context = new FakePluginContext();
        await File.WriteAllTextAsync(Path.Combine(context.StorageDirectory, FanboxSettings.LegacyFileName), LegacyJson);
        await using (var first = new FanboxPlugin(new FanboxArtworkServiceTests.FakeMetadataClient()))
            await first.InitializeAsync(context, CancellationToken.None);
        context.Settings.Set(FanboxSettings.DestinationFolderKey, "Edited");

        await using var second = new FanboxPlugin(new FanboxArtworkServiceTests.FakeMetadataClient());
        await second.InitializeAsync(context, CancellationToken.None);

        Assert.Equal("Edited", context.Settings.Get(FanboxSettings.DestinationFolderKey));
        Assert.Equal(new ImportDestination("Edited", false), second.Destination);
    }

    [Fact]
    public async Task MissingLegacyFile_UsesTheDefaultDestination_AndImportsNothing()
    {
        using var context = new FakePluginContext();
        await using var plugin = new FanboxPlugin(new FanboxArtworkServiceTests.FakeMetadataClient());

        await plugin.InitializeAsync(context, CancellationToken.None);

        Assert.Equal(new ImportDestination("Fanbox", false), plugin.Destination);
        Assert.Equal(FanboxSettings.DefaultDestinationFolder, context.Settings.Get(FanboxSettings.DestinationFolderKey));
    }

    [Fact]
    public async Task UnreadableLegacyFile_RunsOnDefaults_AndLeavesTheFileAlone()
    {
        using var context = new FakePluginContext();
        var legacyPath = Path.Combine(context.StorageDirectory, FanboxSettings.LegacyFileName);
        await File.WriteAllTextAsync(legacyPath, "{ not json");
        await using var plugin = new FanboxPlugin(new FanboxArtworkServiceTests.FakeMetadataClient());

        // The host's ImportLegacy catches the read failure; the plugin's own authorUrls read must not throw either.
        await plugin.InitializeAsync(context, CancellationToken.None);

        Assert.Equal(new ImportDestination("Fanbox", false), plugin.Destination);
        Assert.Equal("{ not json", await File.ReadAllTextAsync(legacyPath));
    }

    [Fact]
    public void LegacyAuthorUrls_AreReadWithoutBeingDeclaredAsAVisibleSetting()
    {
        using var context = new FakePluginContext();
        File.WriteAllText(Path.Combine(context.StorageDirectory, FanboxSettings.LegacyFileName), LegacyJson);

        Assert.Equal("https://creator.fanbox.cc/", FanboxSettings.ReadLegacyAuthorUrls(context.StorageDirectory, _ => { }));
        Assert.DoesNotContain(FanboxSettings.Definitions, definition => definition.Key == FanboxSettings.LegacyAuthorUrlsKey);
        Assert.Null(FanboxSettings.ReadLegacyAuthorUrls(Path.Combine(context.StorageDirectory, "missing"), _ => { }));
    }

    [Fact]
    public void DeclaredSettings_AreOneTextSettingWithTheOneXDefault()
    {
        var definition = Assert.Single(FanboxSettings.Definitions);
        Assert.Equal("destinationFolderName", definition.Key);
        Assert.Equal(SettingKind.Text, definition.Kind);
        Assert.Equal("Fanbox", definition.DefaultValue);
    }
}
