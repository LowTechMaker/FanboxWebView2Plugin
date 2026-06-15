using System.Text.Json;
using System.Text.RegularExpressions;

namespace SceneGallery.Plugin.FanboxWebView2;

internal sealed record FanboxCreatorData(string CreatorId, string Name);

internal sealed record FanboxPostData(
    string PostId,
    string CreatorId,
    string AuthorName,
    string? Title,
    string? Description,
    bool HasAdultContent,
    IReadOnlyList<string> Tags);

internal static partial class FanboxApiModels
{
    public static FanboxCreatorData? ParseCreator(string json, string fallbackCreatorId)
    {
        using var doc = JsonDocument.Parse(json);
        if (!TryBody(doc.RootElement, out var body)) return null;

        var creatorId = FirstString(body, "creatorId", "id") ?? fallbackCreatorId;
        var user = body.TryGetProperty("user", out var userElement) && userElement.ValueKind == JsonValueKind.Object
            ? userElement
            : body;
        var name = FirstString(user, "name", "displayName") ?? creatorId;

        return new FanboxCreatorData(creatorId, name);
    }

    public static FanboxPostData? ParsePost(string json, string fallbackPostId, string? fallbackCreatorId)
    {
        using var doc = JsonDocument.Parse(json);
        if (!TryBody(doc.RootElement, out var body)) return null;

        var postId = FirstString(body, "id") ?? fallbackPostId;
        var creatorId = FirstString(body, "creatorId") ?? fallbackCreatorId;
        if (string.IsNullOrWhiteSpace(creatorId)) return null;

        string? authorName = null;
        if (body.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object)
            authorName = FirstString(user, "name", "displayName");
        authorName ??= FirstString(body, "userName", "creatorName", "authorName") ?? creatorId;

        return new FanboxPostData(
            postId,
            creatorId,
            authorName,
            FirstString(body, "title"),
            ExtractDescription(body),
            FirstBool(body, "hasAdultContent", "isAdultContent", "adultContent") ?? false,
            ExtractTags(body));
    }

    private static bool TryBody(JsonElement root, out JsonElement body)
    {
        body = default;
        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.True)
            return false;
        return root.TryGetProperty("body", out body) && body.ValueKind == JsonValueKind.Object;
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

    private static string? ExtractDescription(JsonElement post)
    {
        var direct = FirstString(post, "excerpt", "description", "text");
        if (!string.IsNullOrWhiteSpace(direct)) return direct;

        if (!post.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Object)
            return null;

        var text = FirstString(body, "text", "html");
        return string.IsNullOrWhiteSpace(text) ? null : HtmlTagPattern().Replace(text, string.Empty).Trim();
    }

    private static IReadOnlyList<string> ExtractTags(JsonElement post)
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

    [GeneratedRegex("<.*?>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagPattern();
}
