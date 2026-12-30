using OwnTV.Core.Playback;

namespace OwnTV.Core.Tests;

/// <summary>Core 1.0.73 StreamHeaders/SourceOverrides behaviour, synthetic header blocks only.</summary>
public sealed class StreamHeadersTests
{
    [Fact]
    public void DecodeCanonicalisesNamesAndDropsReservedAndBlankLines()
    {
        var headers = StreamHeaders.Decode(
            "referrer: https://ref.example/\nUSER-AGENT: Agent/1\nHost: evil.example\n\nnot-a-header\nCookie: a=b");

        Assert.Equal("https://ref.example/", headers["Referer"]);
        Assert.Equal("Agent/1", headers["User-Agent"]);
        Assert.Equal("a=b", headers["Cookie"]);
        Assert.False(headers.ContainsKey("Host"));
        Assert.Equal(3, headers.Count);
    }

    [Fact]
    public void UserAgentOfReturnsTheItemAgentAndNullWhenAbsent()
    {
        Assert.Equal("Agent/1", StreamHeaders.UserAgentOf(StreamHeaders.Decode("User-Agent: Agent/1")));
        Assert.Null(StreamHeaders.UserAgentOf(StreamHeaders.Decode("Cookie: a=b")));
        Assert.Null(StreamHeaders.UserAgentOf(StreamHeaders.Decode(null)));
    }

    [Fact]
    public void ToMpvHeaderFieldsDropsUserAgentAndCommaValuesExceptAuthorization()
    {
        var headers = StreamHeaders.Decode(
            "User-Agent: Agent/1\nReferer: https://ref.example/\nCookie: a,b\nAuthorization: Bearer x,y");

        Assert.Equal(
            "Referer: https://ref.example/,Authorization: Bearer x\\,y",
            StreamHeaders.ToMpvHeaderFields(headers));
    }

    [Fact]
    public void HeadersWithRefererAddsTheSourceRefererOnlyWhenTheItemHasNone()
    {
        Assert.Equal(
            "Cookie: a\nReferer: https://source.example/",
            StreamHeaders.HeadersWithReferer("Cookie: a", " https://source.example/ "));
        Assert.Equal(
            "Referer: https://own.example/",
            StreamHeaders.HeadersWithReferer("Referer: https://own.example/", "https://source.example/"));
        Assert.Equal("Cookie: a", StreamHeaders.HeadersWithReferer("Cookie: a", "  "));
        Assert.Null(StreamHeaders.HeadersWithReferer(null, null));
    }

    [Fact]
    public void EncodeRoundTripsDecodedHeaders()
    {
        var encoded = StreamHeaders.Encode(StreamHeaders.Decode("cookie: a=b\nOrigin: https://o.example"));
        Assert.Equal("Cookie: a=b\nOrigin: https://o.example", encoded);
        Assert.Null(StreamHeaders.Encode(StreamHeaders.Decode(null)));
    }
}
