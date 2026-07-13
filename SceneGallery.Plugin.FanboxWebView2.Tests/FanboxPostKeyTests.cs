namespace SceneGallery.Plugin.FanboxWebView2.Tests;

public sealed class FanboxPostKeyTests
{
    [Theory]
    [InlineData("creator:123", "creator", "123", "creator:123")]
    [InlineData("123", null, "123", "123")]
    [InlineData(":123", null, ":123", ":123")]
    [InlineData("creator:", null, "creator:", "creator:")]
    public void Parse_PreservesStableRepresentation(
        string value,
        string? expectedCreatorId,
        string expectedPostId,
        string expectedStableId)
    {
        var result = FanboxPostKey.Parse(value);

        Assert.Equal(expectedCreatorId, result.CreatorId);
        Assert.Equal(expectedPostId, result.PostId);
        Assert.Equal(expectedStableId, result.StableId);
    }
}
