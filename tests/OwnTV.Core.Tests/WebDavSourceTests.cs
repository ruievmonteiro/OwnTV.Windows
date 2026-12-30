using OwnTV.Core.Files;

namespace OwnTV.Core.Tests;

/// <summary>
/// Core 1.0.73 DownloadServer.address/WebDAV rules: absolute http(s) base without user-info,
/// query or fragment; segment validation; URL shaping with percent-encoding.
/// </summary>
public sealed class WebDavSourceTests
{
    [Fact]
    public void Parse_ValidHttpAndHttpsRoots()
    {
        var http = WebDavSource.Parse("http://dav.test/media");
        Assert.Equal("dav.test", http.Host);
        Assert.Equal("http://dav.test/media/", http.BaseUrl.AbsoluteUri);
        Assert.Equal("http://dav.test/media/Films/", http.ToFolderUrl(["Films"]).AbsoluteUri);

        var https = WebDavSource.Parse("https://dav.test:8443/media/", "alice");
        Assert.Equal(8443, https.BaseUrl.Port);
        Assert.Equal("alice", https.Username);
    }

    [Theory]
    [InlineData("/relative/path")]
    [InlineData("ftp://dav.test/media")]
    [InlineData("http://user:pass@dav.test/media")]
    [InlineData("http://dav.test/media?token=1")]
    [InlineData("http://dav.test/media#frag")]
    [InlineData("http:///media")]
    public void Parse_RejectsUnsafeRoots(string url)
    {
        Assert.Throws<ArgumentException>(() => WebDavSource.Parse(url));
    }

    [Fact]
    public void FolderAndFileUrls_EncodeUnicodeSegments()
    {
        var source = WebDavSource.Parse("http://dav.test/media");

        Assert.Equal(
            "http://dav.test/media/Gr%C3%B6%C3%9Fe/",
            source.ToFolderUrl(["Größe"]).AbsoluteUri);
        Assert.Equal(
            "http://dav.test/media/Gr%C3%B6%C3%9Fe/Filme%20Gr%C3%B6%C3%9Fe.mkv",
            source.ToFileUrl(["Größe"], "Filme Größe.mkv").AbsoluteUri);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData(@"a\b")]
    [InlineData("ctlchar")]
    public void InvalidSegments_AreRejected(string segment)
    {
        Assert.False(WebDavSource.IsValidSegment(segment));
        var source = WebDavSource.Parse("http://dav.test/media");
        Assert.Throws<ArgumentException>(() => source.ToFolderUrl([segment]));
        Assert.Throws<ArgumentException>(() => source.ToFileUrl([], segment));
    }

    [Fact]
    public void Credentials_ToStringNeverContainsThePassword()
    {
        var credentials = new WebDavCredentials("alice", "synthetic-distinctive-secret-7q2w");

        var printed = credentials.ToString();

        Assert.DoesNotContain("synthetic-distinctive-secret-7q2w", printed);
        Assert.Contains("***", printed);
    }

    [Fact]
    public void AuthHeader_IsBasicBase64_AndNullWithoutUsername()
    {
        Assert.Null(WebDavAuth.HeaderValue(null));
        Assert.Null(WebDavAuth.HeaderValue(new WebDavCredentials(null, "x")));
        Assert.Null(WebDavAuth.HeaderValue(new WebDavCredentials("  ", "x")));

        var expected = "Basic " + Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes("alice:synthetic-distinctive-secret-7q2w"));
        Assert.Equal(expected, WebDavAuth.HeaderValue(new WebDavCredentials("alice", "synthetic-distinctive-secret-7q2w")));
    }
}
