using System.IO.Compression;
using System.Net;
using OwnTV.Infrastructure.Catalog;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// XMLTV ingest decompression parity (Core 1.0.73): plain, gzip and XZ streams parse the same;
/// invalid/truncated XZ and over-limit dictionaries fail explicitly; cancellation is honored.
/// Synthetic bytes only, through a stub handler (no network, no real credentials).
/// </summary>
public sealed class XmltvEpgSourceDecompressionTests
{
    private const string Xml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><tv>" +
        "<programme channel=\"ch1\" start=\"20261230120000 +0000\" stop=\"20261230130000 +0000\">" +
        "<title>News</title><desc>A report</desc></programme>" +
        "<programme channel=\"ch1\" start=\"20261230130000 +0000\" stop=\"20261230140000 +0000\">" +
        "<title>Movie</title></programme></tv>";

    // XZ payload (preset 6) of the XML above, generated with Python lzma.
    private const string XzBase64 =
        "/Td6WFoAAATm1rRGAgAhARYAAAB0L+Wj4AFqALtdAB4Py4cR2M5mkQ+DHsr9ezPUf+m32igxdi" +
        "VmIE0qCW1q9ylwODDnzCpzdkgjc2sM/LKBL9Ma63/Tdv1UQHUAO4OYYPoGuugCPm3aFFZmente" +
        "C9gjHlTTU5pd/3983zOq7zn5AR0hEqJhkNC8z8vHUhMefQlzupWu99L0rwfOE4LckDr0pd6n3" +
        "Aavrv0/YlRO/jApilGuxtrsQvx6QzM5XdQ41mHBjgUuC+HZVVwlY8hM5UnKXGAjDjBfAfMAAL" +
        "DRrOBp/+gkAAHXAesCAACtw/TzscRn+wIAAAAABFla";

    [Fact]
    public async Task PlainXmlParses()
    {
        var programmes = await FetchAsync(System.Text.Encoding.UTF8.GetBytes(Xml));
        Assert.Equal(2, programmes.Count);
        Assert.Equal("News", programmes[0].Title);
        Assert.Equal("A report", programmes[0].Description);
        Assert.Equal("Movie", programmes[1].Title);
    }

    [Fact]
    public async Task GzipXmlParses()
    {
        using var ms = new MemoryStream();
        await using (var gz = new GZipStream(ms, CompressionMode.Compress, leaveOpen: true))
        {
            await gz.WriteAsync(System.Text.Encoding.UTF8.GetBytes(Xml));
        }

        var programmes = await FetchAsync(ms.ToArray());
        Assert.Equal(2, programmes.Count);
        Assert.Equal("News", programmes[0].Title);
    }

    [Fact]
    public async Task XzXmlParses()
    {
        var programmes = await FetchAsync(Convert.FromBase64String(XzBase64));
        Assert.Equal(2, programmes.Count);
        Assert.Equal("ch1", programmes[0].ChannelKey);
        Assert.Equal("News", programmes[0].Title);
        Assert.Equal("A report", programmes[0].Description);
        Assert.Equal("Movie", programmes[1].Title);
    }

    [Fact]
    public async Task InvalidXzThrows()
    {
        var bytes = new byte[40];
        Convert.FromHexString("FD377A585A00").CopyTo(bytes);
        for (var i = 6; i < bytes.Length; i++) { bytes[i] = 0xAB; }
        await Assert.ThrowsAnyAsync<Exception>(() => FetchAsync(bytes));
    }

    [Fact]
    public async Task TruncatedXzThrows()
    {
        var xz = Convert.FromBase64String(XzBase64);
        await Assert.ThrowsAnyAsync<Exception>(() => FetchAsync(xz[..100]));
    }

    [Fact]
    public async Task OversizedDictionaryHeaderIsRejectedBeforeDecoding()
    {
        // Stream header (12) + block header (32 bytes total): flags 0, LZMA2 filter 0x21,
        // one property byte 40 (dictionary far above the 128 MiB limit), zero padding + CRC placeholder.
        var bytes = new byte[12 + 32];
        Convert.FromHexString("FD377A585A00").CopyTo(bytes);
        bytes[11] = 0x01;
        bytes[12] = 7;    // block header size = (7+1)*4 = 32 bytes
        bytes[13] = 0x00; // block flags: one filter, no sizes
        bytes[14] = 0x21; // LZMA2 filter id
        bytes[15] = 0x01; // properties size
        bytes[16] = 40;   // dictionary-size property above the limit

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => FetchAsync(bytes));
        Assert.Contains("dictionary", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PreCancelledTokenAbortsFetch()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var source = new XmltvEpgSource(new HttpClient(new StubHandler(
            System.Text.Encoding.UTF8.GetBytes(Xml))));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            source.FetchAsync(1, "http://example.test/guide.xml", null, cts.Token));
    }

    private static async Task<IReadOnlyList<OwnTV.Core.Domain.Programme>> FetchAsync(byte[] bytes)
    {
        var source = new XmltvEpgSource(new HttpClient(new StubHandler(bytes)));
        var batch = await source.FetchAsync(1, "http://example.test/guide.xml", null, TestContext.Current.CancellationToken);
        return batch.Programmes;
    }

    private sealed class StubHandler(byte[] bytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes),
            });
        }
    }
}
