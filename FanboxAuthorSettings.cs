using System.Text.RegularExpressions;

namespace SceneGallery.Plugin.FanboxWebView2;

internal static partial class FanboxAuthorSettings
{
    [GeneratedRegex(@"^(?:(?:https?://)?(?<sub>[A-Za-z][A-Za-z0-9_-]{1,63})\.fanbox\.cc(?:/.*)?|(?:https?://)?(?:www\.)?fanbox\.cc/@(?<path>[A-Za-z][A-Za-z0-9_-]{1,63})(?:/.*)?|@?(?<bare>[A-Za-z][A-Za-z0-9_-]{1,63}))$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CreatorPattern();

    public static IReadOnlyList<string> ParseCreatorIds(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];

        var creators = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawToken in value.Split([',', ';', '\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var token = rawToken.Trim().TrimEnd('/');
            var match = CreatorPattern().Match(token);
            if (!match.Success) continue;

            var id = match.Groups["sub"].Success
                ? match.Groups["sub"].Value
                : match.Groups["path"].Success
                    ? match.Groups["path"].Value
                    : match.Groups["bare"].Value;

            if (seen.Add(id))
                creators.Add(id);
        }

        return creators;
    }

    public static IReadOnlyList<string> ParseCreatorIdsFromLines(IEnumerable<string> lines)
    {
        var creators = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var line in lines)
        {
            foreach (var creator in ParseCreatorIds(RemoveComment(line)))
            {
                if (seen.Add(creator))
                    creators.Add(creator);
            }
        }

        return creators;
    }

    private static string RemoveComment(string line)
    {
        var hash = line.IndexOf('#');
        return hash >= 0 ? line[..hash] : line;
    }
}
