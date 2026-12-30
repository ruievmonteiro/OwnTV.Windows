using OwnTV.Core.Files;

namespace OwnTV.Core.Tests;

/// <summary>Core 1.0.73 SmbAddress rules: smb:// roots, valid segments, UNC shaping. Pure logic.</summary>
public sealed class SmbSourceTests
{
    [Fact]
    public void Parse_SmbRootSplitsHostShareAndBase()
    {
        var source = SmbSource.Parse("smb://nas/media/Films/2024");

        Assert.Equal("nas", source.Host);
        Assert.Equal("media", source.Share);
        Assert.Equal(["Films", "2024"], source.BaseSegments);
        Assert.False(source.Encrypted);
        Assert.Equal(@"\\nas\media\Films\2024", source.RootUncPath);
    }

    [Fact]
    public void Parse_Smb3RootIsEncryptedWithNoBase()
    {
        var source = SmbSource.Parse("smb3://NAS/Media/");

        Assert.True(source.Encrypted);
        Assert.Empty(source.BaseSegments);
        Assert.Equal(@"\\NAS\Media", source.RootUncPath);
    }

    [Theory]
    [InlineData("nas/media")]                    // no scheme
    [InlineData("http://nas/media")]             // wrong scheme
    [InlineData(@"smb://nas\media")]             // backslash
    [InlineData("smb://user@nas/media")]         // credentials embedded in authority
    [InlineData("smb://nas:445/media")]          // port in authority
    [InlineData("smb://nas/media?x=1")]          // query
    [InlineData("smb://nas/media#frag")]         // fragment
    [InlineData("smb://nas")]                    // no share
    [InlineData("smb://nas/media/bad:name")]     // invalid segment char
    [InlineData("smb://nas/media/trailingdot.")] // segment ending in dot
    [InlineData("smb://nas//media")]             // empty interior segment
    [InlineData("smb:///media")]                 // empty host
    public void Parse_RejectsMalformedRoots(string root)
    {
        Assert.Throws<ArgumentException>(() => SmbSource.Parse(root));
    }

    [Fact]
    public void ToUncPath_JoinsBaseAndNavigationSegments()
    {
        var source = SmbSource.Parse("smb://nas/media/Films");

        Assert.Equal(@"\\nas\media\Films\2024\Dune.mkv", source.ToUncPath(["2024", "Dune.mkv"]));
        Assert.Equal(@"\\nas\media\Films", source.ToUncPath([]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData(@"a\b")]
    [InlineData("a:b")]
    [InlineData("a?b")]
    [InlineData("name.")]
    [InlineData("name ")]
    [InlineData("ctrl\tchar")]
    public void InvalidSegments_AreRejected(string segment)
    {
        Assert.False(SmbSource.IsValidSegment(segment));
        var source = SmbSource.Parse("smb://nas/media");
        Assert.Throws<ArgumentException>(() => source.ToUncPath([segment]));
    }

    [Theory]
    [InlineData("Films")]
    [InlineData("2024 Movies")]
    [InlineData("Dune.mkv")]
    [InlineData("a+b[c] (2024)")]
    public void LegitimateSegments_AreAccepted(string segment)
    {
        Assert.True(SmbSource.IsValidSegment(segment));
    }

    [Fact]
    public void Credentials_ToStringNeverContainsThePassword()
    {
        var credentials = new SmbCredentials("alice", "synthetic-distinctive-secret-9f3k");

        var printed = credentials.ToString();

        Assert.DoesNotContain("synthetic-distinctive-secret-9f3k", printed);
        Assert.Contains("***", printed);
        Assert.Contains("alice", printed); // username kept: not a secret in the Core model
    }

    [Fact]
    public void Source_CarriesNoPasswordToPrintOrStore()
    {
        var source = SmbSource.Parse("smb://nas/media") with { Username = "alice" };

        // The record has no password member at all: credentials travel separately, in memory only.
        Assert.DoesNotContain("password", source.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("alice", source.Username);
    }
}
