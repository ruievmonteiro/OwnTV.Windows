using System.Text;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Catalog;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>Playlist header EPG discovery, unique names and failed-import cleanup.</summary>
public sealed class M3uPhase3Tests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ImportAll_ReturnsHttpEpgUrlsFromHeader()
    {
        using var temp = await TempDatabase.CreateAsync();
        const string playlist = """
            #EXTM3U url-tvg="https://epg.example/a.xml,ftp://epg.example/skip.xml,https://epg.example/a.xml"
            #EXTINF:-1 tvg-id="news",News HD
            https://host/live/news.m3u8
            """;

        var result = await new M3uPlaylistImporter(temp.Database).ImportAllAsync(
            new PlaylistImportRequest("Guide", Content: Plays(playlist)), ct: Ct);

        Assert.Equal(["https://epg.example/a.xml"], result.Channels.EpgUrls);
    }

    [Fact]
    public async Task ImportAll_WithoutGuideHeaderHasNoEpgUrls()
    {
        using var temp = await TempDatabase.CreateAsync();
        const string playlist = """
            #EXTM3U
            #EXTINF:-1 tvg-id="news",News HD
            https://host/live/news.m3u8
            """;

        var result = await new M3uPlaylistImporter(temp.Database).ImportAllAsync(
            new PlaylistImportRequest("NoGuide", Content: Plays(playlist)), ct: Ct);

        Assert.Empty(result.Channels.EpgUrls ?? []);
    }

    [Fact]
    public async Task ImportAll_NumbersDuplicateNamesFromDifferentUrls()
    {
        using var temp = await TempDatabase.CreateAsync();
        const string playlist = """
            #EXTM3U
            #EXTINF:-1 tvg-id="news",News HD
            https://host/live/news.m3u8
            """;
        var importer = new M3uPlaylistImporter(temp.Database);

        var first = await importer.ImportAllAsync(
            new PlaylistImportRequest(
                "Provider", "https://host/a.m3u", Content: Plays(playlist)), ct: Ct);
        var second = await importer.ImportAllAsync(
            new PlaylistImportRequest(
                "Provider", "https://host/b.m3u", Content: Plays(playlist)), ct: Ct);
        var third = await importer.ImportAllAsync(
            new PlaylistImportRequest(
                "Provider", "https://host/c.m3u", Content: Plays(playlist)), ct: Ct);

        var names = (await new SqliteSourceRepository(temp.Database).ListAsync(Ct))
            .Select(source => source.Name)
            .ToList();
        Assert.Equal(["Provider", "Provider 2", "Provider 3"], names);
        Assert.NotEqual(first.Channels.SourceId, second.Channels.SourceId);
        Assert.NotEqual(second.Channels.SourceId, third.Channels.SourceId);
    }

    [Fact]
    public async Task ImportAll_ReimportOfSameUrlKeepsItsName()
    {
        using var temp = await TempDatabase.CreateAsync();
        const string playlist = """
            #EXTM3U
            #EXTINF:-1 tvg-id="news",News HD
            https://host/live/news.m3u8
            """;
        var importer = new M3uPlaylistImporter(temp.Database);
        var request = new PlaylistImportRequest(
            "Provider", "https://host/a.m3u", Content: Plays(playlist));

        var first = await importer.ImportAllAsync(request, ct: Ct);
        var second = await importer.ImportAllAsync(request with { Content = Plays(playlist) }, ct: Ct);

        Assert.Equal(first.Channels.SourceId, second.Channels.SourceId);
        var source = Assert.Single(await new SqliteSourceRepository(temp.Database).ListAsync(Ct));
        Assert.Equal("Provider", source.Name);
    }

    [Fact]
    public async Task ImportAll_FailureRemovesTheSourceItJustCreated()
    {
        using var temp = await TempDatabase.CreateAsync();

        await Assert.ThrowsAnyAsync<IOException>(() => new M3uPlaylistImporter(temp.Database).ImportAllAsync(
            new PlaylistImportRequest("Broken", Content: new FailingStream()), ct: Ct));

        Assert.Empty(await new SqliteSourceRepository(temp.Database).ListAsync(Ct));
    }

    [Fact]
    public async Task ImportAll_FailureKeepsAPreExistingSource()
    {
        using var temp = await TempDatabase.CreateAsync();
        const string playlist = """
            #EXTM3U
            #EXTINF:-1 tvg-id="news",News HD
            https://host/live/news.m3u8
            """;
        var importer = new M3uPlaylistImporter(temp.Database);
        var first = await importer.ImportAllAsync(
            new PlaylistImportRequest(
                "Provider", "https://host/a.m3u", Content: Plays(playlist)), ct: Ct);

        await Assert.ThrowsAnyAsync<IOException>(() => importer.ImportAllAsync(
            new PlaylistImportRequest(
                "Provider", "https://host/a.m3u", Content: new FailingStream()), ct: Ct));

        var source = Assert.Single(await new SqliteSourceRepository(temp.Database).ListAsync(Ct));
        Assert.Equal(first.Channels.SourceId, source.Id);
    }

    private static MemoryStream Plays(string playlist) => new(Encoding.UTF8.GetBytes(playlist));

    /// <summary>Fails as soon as the parser reads, after the source row has been created.</summary>
    private sealed class FailingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new IOException("Playlist read failed.");

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            throw new IOException("Playlist read failed.");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            throw new IOException("Playlist read failed.");

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
