using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.FanboxWebView2;

/// <summary>
/// Setting declarations and the one-time import of the SDK 1.x settings file. The host owns the
/// store now; the old <c>webview2-settings.json</c> is only read and is never rewritten or deleted,
/// so rolling back to a 1.x plugin build still finds it.
/// </summary>
internal static class FanboxSettings
{
    internal const string DestinationFolderKey = "destinationFolderName";
    internal const string DefaultDestinationFolder = "Fanbox";

    /// <summary>The 1.x plugin's own settings file (not the host's older <c>settings.json</c>).</summary>
    internal const string LegacyFileName = "webview2-settings.json";

    /// <summary>Legacy key that fed the creator list. It was never a visible setting, so it is not declared.</summary>
    internal const string LegacyAuthorUrlsKey = "authorUrls";

    internal static IReadOnlyList<SettingDefinition> Definitions { get; } =
    [
        new SettingDefinition(DestinationFolderKey, "Destination folder",
            "Folder inserted below the organized import subfolder. Leave empty to skip the provider folder.",
            SettingKind.Text, DefaultDestinationFolder),
    ];

    /// <summary>Declares the settings, then brings <c>destinationFolderName</c> over from the 1.x file when the host has nothing yet.</summary>
    internal static void DefineAndImport(IPluginSettings settings, string storageDirectory, Action<string> warn)
    {
        settings.Define(Definitions);
        settings.ImportLegacy(() => LegacyPluginSettingsReader.Read(
            Path.Combine(storageDirectory, LegacyFileName), [], warn));
    }

    /// <summary>
    /// The 1.x <c>authorUrls</c> text, read once; null when the file is missing or unreadable. The
    /// creator catalog still merges it with <c>fanbox-authors.txt</c> exactly as before.
    /// </summary>
    internal static string? ReadLegacyAuthorUrls(string storageDirectory, Action<string> warn)
    {
        try
        {
            var values = LegacyPluginSettingsReader.Read(Path.Combine(storageDirectory, LegacyFileName), [], warn);
            return values is not null && values.TryGetValue(LegacyAuthorUrlsKey, out var urls) ? urls : null;
        }
        catch (Exception ex)
        {
            warn($"Fanbox legacy settings unreadable, ignoring authorUrls: {ex.Message}");
            return null;
        }
    }
}
