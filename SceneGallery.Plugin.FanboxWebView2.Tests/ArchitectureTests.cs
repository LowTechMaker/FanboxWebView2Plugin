using System.Reflection;
using System.Text.RegularExpressions;
using NetArchTest.Rules;
using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.FanboxWebView2.Tests;

public sealed class ArchitectureTests
{
    private static readonly Type[] Domain = [typeof(FanboxApiModels), typeof(FanboxCreatorData), typeof(FanboxPostData),
        typeof(FanboxAuthorSettings), typeof(FanboxPostKey), typeof(FanboxPageSnapshot), typeof(FanboxPageParseFailure),
        typeof(FanboxPageParseResult), typeof(FanboxPageParser)];
    private static readonly Type[] Application = [typeof(FanboxArtworkService), typeof(FanboxCreatorResolution),
        typeof(FanboxArtworkMapper), typeof(IFanboxMetadataClient)];
    private static readonly Type[] Storage = [typeof(FanboxCreatorCatalog), typeof(FanboxMetadataCache), typeof(PluginSettings)];
    private static readonly Type[] BrowserPolicy = [typeof(FanboxApiClient), typeof(IFanboxNavigator), typeof(FanboxNavigationResult)];
    private static readonly Type[] BrowserRuntime = [typeof(FanboxApiProbe), typeof(FanboxNavigator), typeof(IFanboxWebViewHost),
        typeof(FanboxWebViewHost), typeof(FanboxWebViewShutdown), typeof(FanboxWebView2Client)];
    private static readonly Type[] Adapter = [typeof(FanboxPlugin), typeof(FanboxFilenameRules), typeof(FanboxPluginOperationDrain)];

    [Fact]
    public void EveryProviderType_HasAnExplicitArchitecturalHome()
    {
        var providerNamespace = typeof(FanboxPlugin).Namespace!;
        var actual = typeof(FanboxPlugin).Assembly.GetTypes().Where(type => !type.IsNested &&
            (type.Namespace == providerNamespace ||
             type.Namespace?.StartsWith(providerNamespace + ".", StringComparison.Ordinal) == true))
            .OrderBy(type => type.FullName).ToArray();
        var expected = Domain.Concat(Application).Concat(Storage).Concat(BrowserPolicy).Concat(BrowserRuntime).Concat(Adapter).ToArray();
        Assert.Equal(expected.Length, expected.Distinct().Count());
        Assert.Equal(expected.OrderBy(type => type.FullName), actual);
        Assert.Equal([typeof(FanboxPlugin)], typeof(FanboxPlugin).Assembly.GetExportedTypes());
    }

    [Fact]
    public void PublicContractCapabilitiesAndMetadataRemainCompatible()
    {
        var assembly = typeof(FanboxPlugin).Assembly;
        var entry = typeof(FanboxPlugin);
        Assert.Equal("SceneGallery.Plugin.Fanbox", assembly.GetName().Name);
        Assert.NotNull(entry.GetConstructor(Type.EmptyTypes));
        Assert.Equal(new Version(1, 0, 0, 0), Assert.Single(assembly.GetReferencedAssemblies(),
            reference => reference.Name == "SceneGallery.PluginSdk").Version);
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference =>
            reference.Name!.StartsWith("KoikatsuSceneGallery", StringComparison.Ordinal)
            || reference.Name.StartsWith("SceneGallery.PluginCommon", StringComparison.Ordinal)
            || reference.Name.StartsWith("SceneGallery.Plugin.", StringComparison.Ordinal)
            || reference.Name.StartsWith("NetArchTest", StringComparison.Ordinal));

        Type[] capabilities = [typeof(IPlugin), typeof(IFolderAuthorProvider), typeof(ICardImportProvider),
            typeof(IImportDestinationProvider), typeof(IPluginSettingsProvider), typeof(IDisposable)];
        Assert.Equal(capabilities.SelectMany(type => type.GetInterfaces().Append(type)).Distinct().OrderBy(type => type.FullName),
            entry.GetInterfaces().OrderBy(type => type.FullName));
        var methods = entry.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.Equal(new[]
        {
            "Dispose", "FetchArtworkInfoAsync", "GetArtworkUrl", "GetAuthorInfoAsync", "GetProfileUrl",
            "GetSettingValue", "Initialize", "SetSettingValue", "TryParseArtworkFolderName", "TryParseFilename",
            "TryParseFolderName", "TryParseUrl", "get_DestinationFolderName", "get_Name", "get_ProviderId",
            "get_Settings", "get_UsesRatingFolders", "get_Version",
        }, methods.Select(method => method.Name).OrderBy(name => name, StringComparer.Ordinal));
        Assert.Equal(methods.OrderBy(method => method.ToString()), capabilities
            .SelectMany(capability => entry.GetInterfaceMap(capability).TargetMethods)
            .Distinct().OrderBy(method => method.ToString()));

        using var plugin = new FanboxPlugin();
        Assert.Equal("fanbox", plugin.ProviderId);
        Assert.Equal("Fanbox", plugin.Name);
        Assert.Equal("Fanbox", plugin.DestinationFolderName);
        Assert.False(plugin.UsesRatingFolders);
        Assert.Equal(["destinationFolderName", "openAuthorList", "clearCache"],
            plugin.Settings.Select(setting => setting.Key).ToArray());
        var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToArray();
        Assert.Equal("Imports pixivFANBOX metadata through a WebView2 browser context",
            Assert.Single(metadata, attribute => attribute.Key == "PluginDescription").Value);
        Assert.Equal("https://github.com/lowtechmaker/FanboxWebView2Plugin",
            Assert.Single(metadata, attribute => attribute.Key == "PluginUpdateUrl").Value);
    }

    [Fact]
    public void Domain_IsPureAndCannotReachSdkHostStorageOrBrowser()
        // WebUtility.HtmlDecode is pure parsing; prohibit transport APIs rather than that codec.
        => AssertNoDependencies(Domain, ["SceneGallery.PluginSdk", "SceneGallery.PluginCommon", "System.IO", "System.Net.Http", "System.Net.WebClient", "System.Net.WebRequest", "System.Net.Sockets",
            "Microsoft", "Windows", .. Names(Application.Concat(Storage).Concat(BrowserPolicy).Concat(BrowserRuntime).Concat(Adapter))]);

    [Fact]
    public void Application_UsesSemanticPortsInsteadOfBrowserAndHost()
        => AssertNoDependencies(Application, ["Microsoft.Web", "Windows", "System.Net", "System.IO", "SceneGallery.PluginSdk.IPluginHost",
            .. Names(BrowserPolicy.Concat(BrowserRuntime)), typeof(FanboxPlugin).FullName!]);

    [Fact]
    public void Storage_DoesNotKnowApplicationSdkOrBrowser()
        => AssertNoDependencies(Storage, ["SceneGallery.PluginSdk", "Microsoft", "Windows", "System.Net",
            .. Names(Application.Concat(BrowserPolicy).Concat(BrowserRuntime)), typeof(FanboxPlugin).FullName!]);

    [Fact]
    public void BrowserPolicy_DoesNotKnowNativeBrowserRuntimeOrSdkHost()
        => AssertNoDependencies(BrowserPolicy, ["Microsoft.Web", "Windows", "SceneGallery.PluginSdk", .. Names(BrowserRuntime),
            .. Names(Application.Concat(Storage)), typeof(FanboxPlugin).FullName!]);

    [Theory]
    [InlineData(typeof(OrdinaryViolation))]
    [InlineData(typeof(StaticViolation))]
    [InlineData(typeof(AsyncViolation))]
    public void Guardrail_DetectsOrdinaryStaticAndAsyncMethodDependencies(Type fixture)
    {
        var result = Select([fixture], fixture.Assembly).ShouldNot().HaveDependencyOn("System.Net.Http").GetResult();
        Assert.False(result.IsSuccessful);
    }

    private static string[] Names(IEnumerable<Type> types) => types.Select(type => type.FullName!).ToArray();

    private static PredicateList Select(Type[] types, Assembly assembly)
    {
        var selected = Types.InAssembly(assembly).That().HaveNameMatching("^(" + string.Join("|", types.Select(type => Regex.Escape(type.Name))) + ")$");
        Assert.Equal(types.Length, selected.GetTypes().Count());
        return selected;
    }

    private static void AssertNoDependencies(Type[] types, string[] forbidden)
    {
        var result = Select(types, typeof(FanboxPlugin).Assembly).ShouldNot().HaveDependencyOnAny(forbidden).GetResult();
        Assert.True(result.IsSuccessful, string.Join(", ", result.FailingTypeNames ?? []));
    }

    private sealed class OrdinaryViolation { internal object Create() => new System.Net.Http.HttpClient(); }
    private static class StaticViolation { internal static object Create() => new System.Net.Http.HttpClient(); }
    private sealed class AsyncViolation
    {
        internal async Task<object> Create() { await Task.Yield(); return new System.Net.Http.HttpClient(); }
    }
}
