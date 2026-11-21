using System.Text;
using OwnTV.Backup.Own;
using OwnTV.Core.Ports;

namespace OwnTV.Backup.Own.Tests;

public sealed class OwnBackupPayloadCodecTests
{
    private readonly OwnBackupPayloadCodec _codec = new();

    [Fact]
    public void ProbeDetectsAllSupportedFormats()
    {
        Assert.Equal(BackupFormat.PlainContainer, _codec.Probe(Encoding.ASCII.GetBytes("OWNTVBK1{")));
        Assert.Equal(BackupFormat.EncryptedContainer, _codec.Probe(Encoding.ASCII.GetBytes("OWNTVENC1x")));
        Assert.Equal(BackupFormat.LegacyJson, _codec.Probe(Encoding.UTF8.GetBytes(" {\"schemaVersion\":1}")));
        Assert.Equal(BackupFormat.Unknown, _codec.Probe(Encoding.UTF8.GetBytes("PK\x03\x04")));
    }

    [Fact]
    public async Task PlainRoundTripPreservesFactsAndAssets()
    {
        var payload = Sample();
        using var stream = new MemoryStream();

        await _codec.WriteAsync(payload, stream, password: null, CancellationToken.None);

        var bytes = stream.ToArray();
        Assert.Equal(BackupFormat.PlainContainer, _codec.Probe(bytes));
        Assert.Contains("fav:secret", Encoding.UTF8.GetString(bytes));

        stream.Position = 0;
        var decoded = await _codec.ReadAsync(stream, password: null, CancellationToken.None);
        AssertPayload(decoded, payload);
    }

    [Fact]
    public async Task EncryptedRoundTripHidesPlaintext()
    {
        var payload = Sample();
        using var stream = new MemoryStream();

        await _codec.WriteAsync(payload, stream, password: "correct horse", CancellationToken.None);

        var bytes = stream.ToArray();
        Assert.Equal(BackupFormat.EncryptedContainer, _codec.Probe(bytes));
        Assert.DoesNotContain("fav:secret", Encoding.UTF8.GetString(bytes));

        var decoded = await _codec.ReadAsync(
            new MemoryStream(bytes), "correct horse", CancellationToken.None);
        AssertPayload(decoded, payload);
    }

    [Fact]
    public async Task WrongPasswordIsRejected()
    {
        using var stream = new MemoryStream();
        await _codec.WriteAsync(Sample(), stream, password: "right", CancellationToken.None);
        var bytes = stream.ToArray();

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _codec.ReadAsync(new MemoryStream(bytes), "wrong", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _codec.ReadAsync(new MemoryStream(bytes), password: null, CancellationToken.None));
    }

    [Fact]
    public async Task TamperedCiphertextIsRejected()
    {
        using var stream = new MemoryStream();
        await _codec.WriteAsync(Sample(), stream, password: "secret", CancellationToken.None);
        var bytes = stream.ToArray();
        bytes[^1] ^= 0xFF;

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _codec.ReadAsync(new MemoryStream(bytes), "secret", CancellationToken.None));
    }

    [Fact]
    public async Task LegacyJsonIsReadWithoutHeader()
    {
        const string json = """
            {"schemaVersion":1,"sections":{"Favorites":{"facts":[{"key":"fav:legacy","json":"{}","ms":7,"device":"old","deleted":false}]}},"assets":{"wallpaper/a.png":"AQID"}}
            """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

        Assert.Equal(BackupFormat.LegacyJson, _codec.Probe(stream.ToArray()));
        var decoded = await _codec.ReadAsync(stream, password: null, CancellationToken.None);

        var fact = Assert.Single(decoded.Sections[BackupSection.Favorites].Facts);
        Assert.Equal("fav:legacy", fact.EntityKey);
        Assert.Equal(7, fact.UpdatedAtUtcMs);
        Assert.Equal("old", fact.DeviceId);
        Assert.Equal(new byte[] { 1, 2, 3 }, decoded.Assets["wallpaper/a.png"]);
    }

    [Fact]
    public async Task InvalidLengthIsRejected()
    {
        using var stream = new MemoryStream();
        stream.Write(Encoding.ASCII.GetBytes(FormatConstants.Magic));
        stream.Write(BitConverter.GetBytes(0));
        stream.Position = 0;

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _codec.ReadAsync(stream, password: null, CancellationToken.None));
    }

    [Fact]
    public async Task AssetPathTraversalIsRejected()
    {
        var payload = new BackupPayload(
            1,
            new Dictionary<BackupSection, SectionData>(),
            new Dictionary<string, byte[]> { ["../escape.txt"] = [1] });

        using var stream = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _codec.WriteAsync(payload, stream, password: null, CancellationToken.None));
        Assert.False(AssetPaths.IsValid("wallpaper/../escape.txt"));
        Assert.True(AssetPaths.IsValid(FormatConstants.SubtitlesPrefix + "pt.srt"));
    }

    private static BackupPayload Sample() => new(
        1,
        new Dictionary<BackupSection, SectionData>
        {
            [BackupSection.Favorites] = new(
                BackupSection.Favorites,
                [new Fact("fav:secret", """{"on":true}""", 1_700, "pc", false)])
        },
        new Dictionary<string, byte[]>
        {
            [FormatConstants.WallpaperPrefix + "bg.jpg"] = [0xFF, 0xD8, 0x01],
            [FormatConstants.AvatarsPrefix + "me.png"] = [0x89, 0x50, 0x4E, 0x47]
        });

    private static void AssertPayload(BackupPayload actual, BackupPayload expected)
    {
        Assert.Equal(expected.SchemaVersion, actual.SchemaVersion);
        var fact = Assert.Single(actual.Sections[BackupSection.Favorites].Facts);
        Assert.Equal("fav:secret", fact.EntityKey);
        Assert.Equal("""{"on":true}""", fact.Json);
        Assert.Equal(1_700, fact.UpdatedAtUtcMs);
        Assert.Equal("pc", fact.DeviceId);
        Assert.False(fact.Deleted);
        Assert.Equal(expected.Assets.Count, actual.Assets.Count);
        Assert.Equal(expected.Assets[FormatConstants.WallpaperPrefix + "bg.jpg"],
            actual.Assets[FormatConstants.WallpaperPrefix + "bg.jpg"]);
        Assert.Equal(expected.Assets[FormatConstants.AvatarsPrefix + "me.png"],
            actual.Assets[FormatConstants.AvatarsPrefix + "me.png"]);
    }
}
