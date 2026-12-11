using System.Net;
using System.Net.Http.Headers;
using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class VodDownloadServiceTests
{
    [Fact]
    public async Task ProviderWithoutRangesDownloadsSerially()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await SeedProfileAsync(temp.Database);
        var directory = NewDirectory();
        try
        {
            var payload = new byte[64 * 1024];
            var handler = new PayloadHandler(payload, HttpStatusCode.OK, acceptRanges: false);
            await using var service = new VodDownloadService(
                new MobileVodDownloadStore(temp.Database), directory, new HttpClient(handler));
            _ = service.EnqueueAsync("1:m:1", "Filme", "https://cdn.test/filme.mp4", TestContext.Current.CancellationToken);

            await WaitForAsync(() => service.Downloads.FirstOrDefault()?.State == VodDownloadState.Completed);
            var item = Assert.Single(service.Downloads);
            Assert.Equal(payload.Length, item.BytesDone);
            Assert.Equal(payload.Length, item.BytesTotal);
            Assert.Equal(1, handler.Calls);
            Assert.Equal(payload.Length, new FileInfo(item.TargetPath).Length);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ProviderWithRangesOpensMoreThanOneConnection()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await SeedProfileAsync(temp.Database);
        var directory = NewDirectory();
        try
        {
            var payload = new byte[768 * 1024];
            var handler = new PayloadHandler(payload, HttpStatusCode.PartialContent, acceptRanges: true);
            await using var service = new VodDownloadService(
                new MobileVodDownloadStore(temp.Database), directory, new HttpClient(handler));
            _ = service.EnqueueAsync("1:m:2", "Serie", "https://cdn.test/serie.mp4", TestContext.Current.CancellationToken);

            await WaitForAsync(() => service.Downloads.FirstOrDefault()?.State == VodDownloadState.Completed, 30_000);
            var item = Assert.Single(service.Downloads);
            Assert.True(handler.Calls >= 2, "the ramp did not open another byte-range connection");
            Assert.Equal(payload.Length, item.BytesDone);
            Assert.Equal(payload.Length, new FileInfo(item.TargetPath).Length);
            Assert.Equal(0, item.Connections);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task SessionLimitBacksOffThenRetries()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await SeedProfileAsync(temp.Database);
        var directory = NewDirectory();
        try
        {
            var payload = new byte[32 * 1024];
            var handler = new PayloadHandler(payload, HttpStatusCode.OK, acceptRanges: false, refusalCount: 1);
            await using var service = new VodDownloadService(
                new MobileVodDownloadStore(temp.Database), directory, new HttpClient(handler));
            _ = service.EnqueueAsync("1:m:3", "Filme", "https://cdn.test/filme.mp4", TestContext.Current.CancellationToken);

            await WaitForAsync(() => service.Downloads.FirstOrDefault()?.State == VodDownloadState.Completed, 10_000);
            Assert.Equal(2, handler.Calls);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static string NewDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "owntv-tests", "downloads-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    /// <summary>Mobile downloads are profile-scoped; the service-level tests seed the default profile.</summary>
    private static async Task SeedProfileAsync(OwnTV.Infrastructure.Storage.Mobile.MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command(
            "INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES('P',0,0,0,1)");
        await command.ExecuteNonQueryAsync();
    }

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 10_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail("The download did not reach the expected state within " + timeoutMs + " ms.");
    }

    private sealed class PayloadHandler(
        byte[] payload,
        HttpStatusCode status,
        bool acceptRanges,
        int refusalCount = 0) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var call = Interlocked.Increment(ref _calls);
            if (call <= refusalCount)
            {
                var refusal = new HttpResponseMessage((HttpStatusCode)458);
                refusal.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
                return Task.FromResult(refusal);
            }

            var start = request.Headers.Range?.Ranges.FirstOrDefault()?.From ?? 0;
            var end = request.Headers.Range?.Ranges.FirstOrDefault()?.To ?? payload.Length - 1;
            if (end >= payload.Length)
            {
                end = payload.Length - 1;
            }

            var length = (int)Math.Max(0, end - start + 1);
            var slice = new byte[length];
            Array.Copy(payload, start, slice, 0, length);
            var response = new HttpResponseMessage(status) { Content = new SlowContent(slice) };
            if (acceptRanges)
            {
                response.Headers.AcceptRanges.Add("bytes");
            }

            return Task.FromResult(response);
        }
    }

    private sealed class SlowContent(byte[] payload) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            const int chunkSize = 16 * 1024;
            for (var offset = 0; offset < payload.Length; offset += chunkSize)
            {
                await Task.Delay(20);
                var count = Math.Min(chunkSize, payload.Length - offset);
                await stream.WriteAsync(payload.AsMemory(offset, count));
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = payload.Length;
            return true;
        }
    }
}
