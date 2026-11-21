using System.Net;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Updates.Tests;

public class GitHubReleaseSourceTests
{
    private const string ReleaseJson = """
        {
          "tag_name": "v0.3.0",
          "name": "OwnTV 0.3",
          "body": "Novidades no player",
          "html_url": "https://github.com/ruievmonteiro/OwnTV.Windows/releases/tag/v0.3.0",
          "published_at": "2026-11-20T10:00:00Z",
          "assets": [
            { "name": "OwnTV.exe", "size": 10, "browser_download_url": "https://github.com/o/r/releases/download/v0.3.0/OwnTV.exe" },
            { "name": "Source.zip", "size": 11, "browser_download_url": "https://github.com/o/r/releases/download/v0.3.0/Source.zip" },
            { "name": "OwnTV.zip", "size": 12, "browser_download_url": "https://github.com/o/r/releases/download/v0.3.0/OwnTV.zip" }
          ]
        }
        """;

    [Fact]
    public async Task CheckAsync_ParsesReleaseAndPrefersPortableAsset()
    {
        using var handler = new StubHandler(HttpStatusCode.OK, ReleaseJson);
        using var http = new HttpClient(handler);
        using var source = new GitHubReleaseSource("owner/repo", http);

        var info = await source.CheckAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(info);
        Assert.Equal("v0.3.0", info.Version);
        Assert.Equal("Novidades no player", info.Notes);
        Assert.Collection(
            info.Assets,
            first =>
            {
                Assert.Equal("OwnTV.zip", first.Name);
                Assert.Equal(12, first.SizeBytes);
            },
            second => Assert.Equal("OwnTV.exe", second.Name));
        Assert.True(info.PublishedAt.HasValue);
        Assert.Equal("OwnTV/1.0", handler.UserAgent);
    }

    [Fact]
    public async Task CheckAsync_ReturnsNullWhenRepositoryHasNoReleases()
    {
        using var handler = new StubHandler(HttpStatusCode.NotFound, "{}");
        using var http = new HttpClient(handler);
        using var source = new GitHubReleaseSource("owner/repo", http);

        Assert.Null(await source.CheckAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CheckAsync_ExplainsRateLimiting()
    {
        using var handler = new StubHandler(HttpStatusCode.Forbidden, "{}");
        using var http = new HttpClient(handler);
        using var source = new GitHubReleaseSource("owner/repo", http);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => source.CheckAsync(TestContext.Current.CancellationToken));
        Assert.Contains("GitHub", ex.Message);
    }

    [Fact]
    public async Task Downloader_RejectsForeignHosts()
    {
        var downloader = new UpdateDownloader(new HttpClient(new StubHandler(HttpStatusCode.OK, "x")));
        var asset = new UpdateAsset("bad.zip", new Uri("https://example.com/bad.zip"), 1);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            downloader.DownloadAsync(asset, Path.GetTempPath(), ct: TestContext.Current.CancellationToken));
    }

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public string? UserAgent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Headers.TryGetValues("User-Agent", out var values))
            {
                UserAgent = string.Join(" ", values);
            }

            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body)
            });
        }
    }
}
