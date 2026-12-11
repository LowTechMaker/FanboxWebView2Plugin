namespace SceneGallery.Plugin.FanboxWebView2;

/// <summary>Owns the legacy settings/file merge and creator-list persistence.</summary>
internal sealed class FanboxCreatorCatalog(string directory, Func<string?> legacyAuthors, Action<string> log)
{
    private readonly object _gate = new();
    private string ListPath => Path.Combine(directory, "fanbox-authors.txt");
    private const string Header = "# One Fanbox creator URL or ID per line.\r\n# Examples:\r\n# https://creatorname.fanbox.cc/\r\n# https://www.fanbox.cc/@creatorname\r\n# creatorname\r\n";

    internal IReadOnlyList<string> Load()
    {
        lock (_gate)
        {
            var fromSettings = FanboxAuthorSettings.ParseCreatorIds(legacyAuthors());
            if (!File.Exists(ListPath)) return fromSettings;
            try
            {
                return fromSettings.Concat(FanboxAuthorSettings.ParseCreatorIdsFromLines(File.ReadLines(ListPath)))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception ex)
            {
                log($"Fanbox WebView2 author list unreadable: {ex.Message}");
                return fromSettings;
            }
        }
    }

    /// <summary>Creates the list file when missing and returns its path, or null when that failed.</summary>
    internal string? PrepareListFile()
    {
        try
        {
            lock (_gate) EnsureFile();
            return ListPath;
        }
        catch (Exception ex)
        {
            log($"Fanbox WebView2 failed to open author list: {ex.Message}");
            return null;
        }
    }

    internal void Append(string creatorId)
    {
        lock (_gate)
        {
            if (Load().Contains(creatorId, StringComparer.OrdinalIgnoreCase))
            {
                log($"Fanbox WebView2 creator '{creatorId}' is already in the author list.");
                return;
            }
            var url = $"https://{creatorId}.fanbox.cc/";
            try
            {
                EnsureFile();
                File.AppendAllText(ListPath, url + "\r\n");
                log($"Fanbox WebView2 added creator '{url}' to author list.");
            }
            catch (Exception ex) { log($"Fanbox WebView2 failed to save creator to author list: {ex.Message}"); }
        }
    }

    private void EnsureFile()
    {
        if (!File.Exists(ListPath)) File.WriteAllText(ListPath, Header);
    }
}
