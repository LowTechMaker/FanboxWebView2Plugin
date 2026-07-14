using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SceneGallery.Plugin.FanboxWebView2;

internal sealed record FanboxPageSnapshot(
    string? Href,
    string? CanonicalUrl,
    string? OpenGraphUrl,
    string? OpenGraphTitle,
    string? TwitterTitle,
    string? DocumentTitle,
    string? OpenGraphDescription,
    string? MetaDescription,
    string? Keywords,
    string? HydrationJson,
    string? Text);

internal enum FanboxPageParseFailure
{
    None,
    NotFound,
    MissingCreator,
    MissingMetadata,
}

internal sealed record FanboxPageParseResult(
    FanboxPostData? Data,
    FanboxPageParseFailure Failure);

internal static partial class FanboxPageParser
{
    private sealed record PagePostMetadata(
        string? CreatorId,
        string? AuthorName,
        string? Title,
        string? Description,
        bool HasAdultContent,
        IReadOnlyList<string> Tags);

    [GeneratedRegex(@"https?://(?<sub>[A-Za-z][A-Za-z0-9_-]{1,63})\.fanbox\.cc/posts/(?<post>\d{3,12})", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CreatorPostUrlPattern();

    [GeneratedRegex(@"https?://(?:www\.)?fanbox\.cc/@(?<path>[A-Za-z][A-Za-z0-9_-]{1,63})/posts/(?<post>\d{3,12})", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CreatorPathPostUrlPattern();

    public static FanboxPageSnapshot DeserializeSnapshot(string json)
        => JsonSerializer.Deserialize<FanboxPageSnapshot>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
        }) ?? EmptySnapshot();

    public static FanboxPageParseResult ParsePost(FanboxPageSnapshot snapshot, string postId)
    {
        if (LooksLike404Page(snapshot.Href))
            return new FanboxPageParseResult(null, FanboxPageParseFailure.NotFound);

        var embedded = ParseHydrationMetadata(snapshot.HydrationJson, postId);
        var actualCreatorId = embedded?.CreatorId
                              ?? ExtractCreatorIdFromPostUrl(snapshot.CanonicalUrl, postId)
                              ?? ExtractCreatorIdFromPostUrl(snapshot.OpenGraphUrl, postId);
        if (string.IsNullOrWhiteSpace(actualCreatorId))
            return new FanboxPageParseResult(null, FanboxPageParseFailure.MissingCreator);

        var (titleFromMeta, authorFromTitle) = SplitFanboxTitle(SelectMetaTitle(snapshot));
        var title = embedded?.Title ?? titleFromMeta;
        var authorName = embedded?.AuthorName ?? authorFromTitle ?? actualCreatorId;
        var description = embedded?.Description ?? CleanPageText(SelectMetaDescription(snapshot));
        var tags = embedded?.Tags.Count > 0 ? embedded.Tags : ExtractKeywordTags(snapshot.Keywords);
        var text = snapshot.Text ?? string.Empty;
        var looksMissing = text.Contains("404", StringComparison.OrdinalIgnoreCase)
                           || text.Contains("not found", StringComparison.OrdinalIgnoreCase)
                           || text.Contains("削除", StringComparison.OrdinalIgnoreCase)
                           || text.Contains("非公開", StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(title) && looksMissing)
            return new FanboxPageParseResult(null, FanboxPageParseFailure.MissingMetadata);

        return new FanboxPageParseResult(
            new FanboxPostData(
                postId,
                actualCreatorId,
                authorName,
                string.IsNullOrWhiteSpace(title) ? postId : title,
                description,
                embedded?.HasAdultContent == true || LooksAdult(text, snapshot.Keywords),
                tags),
            FanboxPageParseFailure.None);
    }

    public static string? SelectMetaTitle(FanboxPageSnapshot snapshot)
        => FirstJavaScriptTruthyString(
            snapshot.OpenGraphTitle,
            snapshot.TwitterTitle,
            snapshot.DocumentTitle);

    private static string? SelectMetaDescription(FanboxPageSnapshot snapshot)
        => FirstJavaScriptTruthyString(
            snapshot.OpenGraphDescription,
            snapshot.MetaDescription);

    private static string? FirstJavaScriptTruthyString(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrEmpty(value));

    private static FanboxPageSnapshot EmptySnapshot()
        => new(null, null, null, null, null, null, null, null, null, null, null);

    private static (string? Title, string? AuthorName) SplitFanboxTitle(string? rawTitle)
    {
        var title = CleanPageText(rawTitle);
        if (string.IsNullOrWhiteSpace(title))
            return (null, null);

        var parts = title.Split('｜', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 3 && parts[^1].Contains("FANBOX", StringComparison.OrdinalIgnoreCase))
            return (string.Join("｜", parts[..^2]), parts[^2]);
        if (parts.Length >= 2)
            return (parts[0], parts[1]);

        parts = title.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 3 && parts[^1].Contains("FANBOX", StringComparison.OrdinalIgnoreCase))
            return (string.Join("|", parts[..^2]), parts[^2]);
        if (parts.Length >= 2)
            return (parts[0], parts[1]);

        return (title, null);
    }

    private static string? ExtractCreatorIdFromPostUrl(string? url, string postId)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;

        var subdomain = CreatorPostUrlPattern().Match(url);
        if (subdomain.Success && NormalizePostId(subdomain.Groups["post"].Value) == NormalizePostId(postId))
            return subdomain.Groups["sub"].Value;

        var path = CreatorPathPostUrlPattern().Match(url);
        if (path.Success && NormalizePostId(path.Groups["post"].Value) == NormalizePostId(postId))
            return path.Groups["path"].Value;

        return null;
    }

    private static bool LooksLike404Page(string? href)
    {
        if (string.IsNullOrWhiteSpace(href)) return false;
        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri)) return false;
        var path = uri.AbsolutePath.TrimEnd('/');
        return string.Equals(path, "/404", StringComparison.OrdinalIgnoreCase)
               || path.EndsWith("/404", StringComparison.OrdinalIgnoreCase);
    }

    private static PagePostMetadata? ParseHydrationMetadata(string? json, string postId)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            return TryFindPostElement(doc.RootElement, postId, out var post)
                ? ReadPostMetadata(post)
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryFindPostElement(JsonElement element, string postId, out JsonElement post)
    {
        post = default;

        if (element.ValueKind == JsonValueKind.Object)
        {
            var id = FirstString(element, "id", "postId");
            if (NormalizePostId(id) == NormalizePostId(postId)
                && (element.TryGetProperty("creatorId", out _)
                    || element.TryGetProperty("user", out _)
                    || element.TryGetProperty("title", out _)))
            {
                post = element;
                return true;
            }

            foreach (var property in element.EnumerateObject())
                if (TryFindPostElement(property.Value, postId, out post))
                    return true;
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                if (TryFindPostElement(item, postId, out post))
                    return true;
        }

        return false;
    }

    private static PagePostMetadata ReadPostMetadata(JsonElement post)
    {
        var creatorId = FirstString(post, "creatorId");
        string? authorName = null;
        if (post.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object)
            authorName = FirstString(user, "name", "displayName");

        authorName ??= FirstString(post, "userName", "creatorName", "authorName");

        return new PagePostMetadata(
            creatorId,
            authorName,
            FirstString(post, "title"),
            ExtractJsonDescription(post),
            FirstBool(post, "hasAdultContent", "isAdultContent", "adultContent") ?? false,
            ExtractJsonTags(post));
    }

    private static string? ExtractJsonDescription(JsonElement post)
    {
        var direct = FirstString(post, "excerpt", "description", "text");
        if (!string.IsNullOrWhiteSpace(direct)) return CleanPageText(direct);

        if (!post.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Object)
            return null;

        var text = FirstString(body, "text", "html");
        if (string.IsNullOrWhiteSpace(text)) return null;
        return CleanPageText(HtmlTagPattern().Replace(text, string.Empty));
    }

    private static IReadOnlyList<string> ExtractJsonTags(JsonElement post)
    {
        if (!post.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Array)
            return [];

        var result = new List<string>();
        foreach (var tag in tags.EnumerateArray())
        {
            var name = tag.ValueKind switch
            {
                JsonValueKind.String => tag.GetString(),
                JsonValueKind.Object => FirstString(tag, "name", "tag"),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(name))
                result.Add(name);
        }

        return result;
    }

    private static string? FirstString(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.String) return value.GetString();
            if (value.ValueKind == JsonValueKind.Number) return value.GetRawText();
        }

        return null;
    }

    private static bool? FirstBool(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.True) return true;
            if (value.ValueKind == JsonValueKind.False) return false;
        }

        return null;
    }

    private static string? NormalizePostId(string? value)
    {
        var post = value?.TrimStart('0');
        return string.IsNullOrWhiteSpace(post) ? null : post;
    }

    private static string? CleanPageText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return WebUtility.HtmlDecode(value).ReplaceLineEndings(" ").Trim();
    }

    private static IReadOnlyList<string> ExtractKeywordTags(string? keywords)
        => string.IsNullOrWhiteSpace(keywords)
            ? []
            : keywords.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(tag => !tag.Equals("pixivFANBOX", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

    private static bool LooksAdult(string text, string? keywords)
        => text.Contains("R-18", StringComparison.OrdinalIgnoreCase)
           || text.Contains("R-18G", StringComparison.OrdinalIgnoreCase)
           || (keywords?.Contains("R-18", StringComparison.OrdinalIgnoreCase) == true)
           || text.Contains("成人", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex("<.*?>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagPattern();
}
