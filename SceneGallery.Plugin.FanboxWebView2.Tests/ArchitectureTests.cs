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
    private static readonly Type[] Storage = [typeof(FanboxCreatorCatalog), typeof(FanboxMetadataCache)];
    // IFanboxAccountSession is the yes/no port the account actions and status use; it names no browser type.
    private static readonly Type[] BrowserPolicy = [typeof(FanboxApiClient), typeof(IFanboxNavigator), typeof(FanboxNavigationResult),
        typeof(IFanboxAccountSession)];
    // The page, its shutdown and the profile-bound process are Core (WebViewPage) and the host (profile lease);
    // what stays here is the Fanbox-specific navigation on top of the IWebViewPage port.
    private static readonly Type[] BrowserRuntime = [typeof(FanboxApiProbe), typeof(FanboxNavigator), typeof(FanboxWebView2Client)];
    // FanboxAccount is the SDK 2.1 IAccountStatus plus the Sign in / Sign out actions, composed by FanboxPlugin.
    private static readonly Type[] Adapter = [typeof(FanboxPlugin), typeof(FanboxFilenameRules), typeof(FanboxSettings), typeof(FanboxAccount)];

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
    public async Task PublicContractCapabilitiesAndReferencesMatchSdk2AndCore1()
    {
        var assembly = typeof(FanboxPlugin).Assembly;
        var entry = typeof(FanboxPlugin);
        Assert.Equal("SceneGallery.Plugin.Fanbox", assembly.GetName().Name);
        Assert.NotNull(entry.GetConstructor(Type.EmptyTypes));
        var references = assembly.GetReferencedAssemblies();
        Assert.Equal(new Version(2, 0, 0, 0), Assert.Single(references, reference => reference.Name == "SceneGallery.PluginSdk").Version);
        Assert.Equal(new Version(1, 0, 0, 0), Assert.Single(references, reference => reference.Name == "SceneGallery.PluginCore").Version);
        Assert.DoesNotContain(references, reference =>
            reference.Name!.StartsWith("KoikatsuSceneGallery", StringComparison.Ordinal)
            || reference.Name.StartsWith("SceneGallery.PluginCommon", StringComparison.Ordinal)
            || reference.Name.StartsWith("SceneGallery.Plugin.", StringComparison.Ordinal)
            || reference.Name.StartsWith("NetArchTest", StringComparison.Ordinal));

        // Fanbox's abilities: artwork metadata and author profiles. No author-post listing, no folder import.
        Type[] capabilities = [typeof(IPlugin), typeof(IArtworkSource), typeof(IAuthorSource), typeof(IAsyncDisposable)];
        Assert.Equal(capabilities.SelectMany(type => type.GetInterfaces().Append(type)).Distinct().OrderBy(type => type.FullName),
            entry.GetInterfaces().OrderBy(type => type.FullName));
        var methods = entry.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.Equal(new[]
        {
            "DisposeAsync", "FetchAsync", "GetArtworkUrl", "GetAuthorAsync", "GetProfileUrl", "InitializeAsync",
            "TryParseUrl", "get_CanRefresh", "get_Destination", "get_ProviderId",
        }, methods.Select(method => method.Name).OrderBy(name => name, StringComparer.Ordinal));

        var plugin = new FanboxPlugin();
        Assert.Equal("fanbox", plugin.ProviderId);
        Assert.Equal(new ImportDestination("Fanbox", false), plugin.Destination);
        Assert.False(plugin.CanRefresh);
        await plugin.DisposeAsync();
        await plugin.DisposeAsync();
    }

    [Fact]
    public void Domain_IsPureAndCannotReachSdkCoreStorageOrBrowser()
        // WebUtility.HtmlDecode is pure parsing; prohibit transport APIs rather than that codec.
        => AssertNoDependencies(Domain, ["SceneGallery.PluginSdk", "SceneGallery.PluginCore", "System.IO", "System.Net.Http", "System.Net.WebClient", "System.Net.WebRequest", "System.Net.Sockets",
            "Microsoft", "Windows", .. Names(Application.Concat(Storage).Concat(BrowserPolicy).Concat(BrowserRuntime).Concat(Adapter))]);

    [Fact]
    public void Application_UsesSemanticPortsInsteadOfBrowserAndHost()
        => AssertNoDependencies(Application, ["Microsoft.Web", "Windows", "System.Net", "System.IO", "SceneGallery.PluginCore.WebView",
            "SceneGallery.PluginSdk.IPluginContext", "SceneGallery.PluginSdk.IBrowserProfiles", "SceneGallery.PluginSdk.IBrowserProfileLease",
            .. Names(BrowserPolicy.Concat(BrowserRuntime)), typeof(FanboxPlugin).FullName!]);

    [Fact]
    public void Storage_DoesNotKnowApplicationSdkOrBrowser()
        => AssertNoDependencies(Storage, ["SceneGallery.PluginSdk", "SceneGallery.PluginCore.WebView", "Microsoft", "Windows", "System.Net",
            .. Names(Application.Concat(BrowserPolicy).Concat(BrowserRuntime)), typeof(FanboxPlugin).FullName!]);

    [Fact]
    public void BrowserPolicy_DoesNotKnowNativeBrowserRuntimeOrSdkHost()
        => AssertNoDependencies(BrowserPolicy, ["Microsoft.Web", "Windows", "SceneGallery.PluginSdk", "SceneGallery.PluginCore.WebView",
            .. Names(BrowserRuntime), .. Names(Application.Concat(Storage)), typeof(FanboxPlugin).FullName!]);

    [Fact]
    public void BrowserRuntime_DoesNotKnowTheHostContextOrProviderServices()
        // The client holds the lease it was given so it can release the profile after the browser closes,
        // and it is itself the IFanboxMetadataClient the application talks to; everything else the host owns
        // (context, settings, user interaction) and every provider service stays out of this layer.
        => AssertNoDependencies(BrowserRuntime, ["SceneGallery.PluginSdk.IPluginContext", "SceneGallery.PluginSdk.IPluginSettings",
            "SceneGallery.PluginSdk.IUserInteraction", .. NamesExcept(Application.Concat(Storage), typeof(IFanboxMetadataClient))]);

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

    private static string[] NamesExcept(IEnumerable<Type> types, params Type[] allowed)
        => types.Where(type => !allowed.Contains(type)).Select(type => type.FullName!).ToArray();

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
