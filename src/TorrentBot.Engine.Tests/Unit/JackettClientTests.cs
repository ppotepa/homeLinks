using System.Net;
using TorrentBot.Integrations.Clients;

namespace TorrentBot.Engine.Tests.Unit;

public sealed class JackettClientTests
{
    [Fact]
    public async Task Rejected_api_key_is_reported_instead_of_no_results()
    {
        var client = Create(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.SearchAsync("ubuntu"));
        Assert.Contains("JACKETT_API_KEY", error.Message);
    }

    [Fact]
    public async Task One_working_indexer_is_enough()
    {
        var client = Create(request => request.RequestUri!.AbsolutePath.Contains("/good/")
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"Results":[{"Title":"Ubuntu","Seeders":5}]}""") }
            : new HttpResponseMessage(HttpStatusCode.InternalServerError));
        Assert.Equal("Ubuntu", Assert.Single(await client.SearchAsync("ubuntu")).Title);
    }

    private static JackettClient Create(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(new HttpClient(new Handler(respond)), "http://jackett", "key", "good,bad");

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }
}
