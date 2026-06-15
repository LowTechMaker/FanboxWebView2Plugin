namespace SceneGallery.Plugin.FanboxWebView2;

internal readonly record struct FanboxPostKey(string? CreatorId, string PostId)
{
    public string StableId => CreatorId is null ? PostId : $"{CreatorId}:{PostId}";

    public static FanboxPostKey Parse(string id)
    {
        var separator = id.IndexOf(':');
        return separator > 0 && separator < id.Length - 1
            ? new FanboxPostKey(id[..separator], id[(separator + 1)..])
            : new FanboxPostKey(null, id);
    }
}
