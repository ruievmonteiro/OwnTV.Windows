using OwnTV.Core.Playback;

namespace OwnTV.Core.Tests;

public sealed class TrailerKeysTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(",")]
    [InlineData(" , ")]
    [InlineData(", ,")]
    public void FirstValidKey_ReturnsNull_WhenNoKeyIsPresent(string? value) =>
        Assert.Null(TrailerKeys.FirstValidKey(value));

    [Theory]
    [InlineData("B6Z9MM1LhEA", "B6Z9MM1LhEA")]
    [InlineData(" B6Z9MM1LhEA ", "B6Z9MM1LhEA")]
    [InlineData(" , B6Z9MM1LhEA , other", "B6Z9MM1LhEA")]
    [InlineData(", , B6Z9MM1LhEA", "B6Z9MM1LhEA")]
    public void FirstValidKey_ReturnsTrimmedFirstKey(string value, string expected) =>
        Assert.Equal(expected, TrailerKeys.FirstValidKey(value));
}
