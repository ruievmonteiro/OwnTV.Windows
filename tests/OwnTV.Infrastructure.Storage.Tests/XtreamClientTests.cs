using System.Net;
using System.Text;
using OwnTV.Core.F2;
using OwnTV.Infrastructure.Catalog;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class XtreamClientTests
{
    [Fact]
    public async Task XtreamRequests_SendConfiguredUserAgent_AndOmitItWhenBlank()
    {
        var handler = new JsonHandler();
        using var http = new HttpClient(handler);
        var client = new XtreamClient(http);

        await client.AccountStatusAsync(
            new XtreamAccount("http://panel.example", "user", "password", UserAgent: "OwnTV test"),
            TestContext.Current.CancellationToken);
        await client.AccountStatusAsync(
            new XtreamAccount("http://panel.example", "user", "password"),
            TestContext.Current.CancellationToken);

        Assert.Equal("OwnTV test", handler.Requests[0].Headers.UserAgent.ToString());
        Assert.Empty(handler.Requests[1].Headers.UserAgent);
    }

    private sealed class JsonHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            });
        }
    }
}
