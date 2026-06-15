using System.Text.Json;
using System.Text.Json.Serialization;

namespace SceneGallery.Plugin.FanboxWebView2;

internal sealed class PluginSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string DestinationFolderName { get; set; } = "Fanbox";
    public string? AuthorUrls { get; set; }

    public static PluginSettings Load(string storageDirectory, Action<string> log)
    {
        var path = Path.Combine(storageDirectory, "webview2-settings.json");
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                return JsonSerializer.Deserialize<PluginSettings>(json, JsonOptions) ?? new();
            }
        }
        catch (Exception ex)
        {
            log($"Fanbox WebView2 settings unreadable, using defaults: {ex.Message}");
        }

        var settings = new PluginSettings();
        settings.Save(storageDirectory, log);
        return settings;
    }

    public void Save(string storageDirectory, Action<string> log)
    {
        var path = Path.Combine(storageDirectory, "webview2-settings.json");
        try
        {
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            log($"Fanbox WebView2 settings save failed: {ex.Message}");
        }
    }
}
