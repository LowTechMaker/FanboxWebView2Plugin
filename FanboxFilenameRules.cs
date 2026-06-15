using System.Text.RegularExpressions;
using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.FanboxWebView2;

internal static partial class FanboxFilenameRules
{
    public const string ProviderId = "fanbox";

    [GeneratedRegex(@"(?:https?://)?(?:(?<sub>[A-Za-z][A-Za-z0-9_-]{1,63})\.fanbox\.cc|(?:www\.)?fanbox\.cc/@(?<path>[A-Za-z][A-Za-z0-9_-]{1,63}))/posts/(?<post>\d{3,12})", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PostUrlPattern();

    [GeneratedRegex(@"(?:^|[ _.-])(?:fanbox|posts?)[ _.-]*(?<post>\d{3,12})(?:\D|$)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex MarkedPostPattern();

    [GeneratedRegex(@"^(?<post>\d{3,12})_(?<page>\d{1,4})(?:\.|$)", RegexOptions.CultureInvariant)]
    private static partial Regex GalleryDlPattern();

    [GeneratedRegex(@"[\(\[](?<post>\d{3,12})[\)\]]\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex BracketedPostPattern();

    [GeneratedRegex(@"^(?:https?://)?(?:(?<sub>[A-Za-z][A-Za-z0-9_-]{1,63})\.fanbox\.cc|(?:www\.)?fanbox\.cc/@(?<path>[A-Za-z][A-Za-z0-9_-]{1,63}))/?.*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CreatorUrlPattern();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_-]{1,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex CreatorIdPattern();

    public static ArtworkId? TryParseFile(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;

        var name = Path.GetFileName(fileName);
        var url = PostUrlPattern().Match(name);
        if (url.Success) return FromUrl(url);

        var marked = MarkedPostPattern().Match(name);
        if (marked.Success) return FromPostId(marked.Groups["post"].Value);

        var galleryDl = GalleryDlPattern().Match(name);
        return galleryDl.Success ? FromPostId(galleryDl.Groups["post"].Value) : null;
    }

    public static ArtworkId? TryParseUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;

        var match = PostUrlPattern().Match(url);
        return match.Success ? FromUrl(match) : null;
    }

    public static ArtworkId? TryParseArtworkFolder(string folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName)) return null;

        var url = PostUrlPattern().Match(folderName);
        if (url.Success) return FromUrl(url);

        var bracketed = BracketedPostPattern().Match(folderName);
        if (bracketed.Success) return FromPostId(bracketed.Groups["post"].Value);

        return TryParseFile(folderName);
    }

    public static ParsedAuthor? TryParseAuthorFolder(string folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName)) return null;
        var name = folderName.Trim();
        var id = NormalizeCreatorId(ExtractParenthesizedId(name))
                 ?? NormalizeCreatorId(ExtractBracketedId(name))
                 ?? NormalizeCreatorId(name, requireExplicitFanboxUrl: true);

        if (id is null) return null;

        return new ParsedAuthor(new AuthorKey(ProviderId, id), name);
    }

    private static ArtworkId? FromUrl(Match match)
    {
        var creator = match.Groups["sub"].Success
            ? match.Groups["sub"].Value
            : match.Groups["path"].Value;
        var post = NormalizePostId(match.Groups["post"].Value);
        return post is null ? null : new ArtworkId(ProviderId, new FanboxPostKey(creator, post).StableId);
    }

    private static ArtworkId? FromPostId(string value)
    {
        var post = NormalizePostId(value);
        return post is null ? null : new ArtworkId(ProviderId, post);
    }

    private static string? NormalizePostId(string value)
    {
        var post = value.TrimStart('0');
        return post.Length == 0 ? null : post;
    }

    private static string? NormalizeCreatorId(string? value, bool requireExplicitFanboxUrl = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();

        var url = CreatorUrlPattern().Match(trimmed);
        if (url.Success)
            return url.Groups["sub"].Success ? url.Groups["sub"].Value : url.Groups["path"].Value;

        if (requireExplicitFanboxUrl) return null;
        return CreatorIdPattern().IsMatch(trimmed) ? trimmed : null;
    }

    private static string? ExtractParenthesizedId(string value)
    {
        var start = value.LastIndexOf('(');
        var end = value.LastIndexOf(')');
        return start >= 0 && end > start ? value[(start + 1)..end].Trim() : null;
    }

    private static string? ExtractBracketedId(string value)
    {
        var start = value.LastIndexOf('[');
        var end = value.LastIndexOf(']');
        return start >= 0 && end > start ? value[(start + 1)..end].Trim() : null;
    }
}
