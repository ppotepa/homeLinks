using System.Net;
using TorrentBot.Integrations.Clients;
using TorrentBot.Plugins.Downloads;
using TorrentBot.Plugins.Downloads.Downloaders;

namespace TorrentBot.Engine.Tests.Unit;

public sealed class TorrentTrackingTests
{
    private const string Hash = "0123456789abcdef0123456789abcdef01234567";
    private readonly List<string> _posts = [];
    private string _torrents = "[]";
    private string? _afterAdd;
    private int _logins;
    private bool _expired;

    [Fact]
    public async Task Added_torrent_is_found_by_its_hash_and_not_by_position()
    {
        _afterAdd = $"[{Torrent(Hash, "downloading", 0.1)},{Torrent("ffff", "stalledUP", 1)}]";
        var ticket = await CreateDownloader().StartAsync(new DownloadStartRequest(Provider: "torrent", Magnet: $"magnet:?xt=urn:btih:{Hash.ToUpperInvariant()}&dn=x"));
        Assert.Equal(Hash, ticket.DownloadId);
    }

    [Theory]
    [InlineData("stalledUP", 1, "completed")]
    [InlineData("stoppedUP", 1, "completed")]
    [InlineData("checkingUP", 1, "checkingUP")]
    [InlineData("moving", 1, "moving")]
    [InlineData("downloading", 0.5, "downloading")]
    [InlineData("stoppedDL", 0.5, "paused")]
    [InlineData("missingFiles", 1, "failed")]
    public async Task State_tells_when_the_files_are_ready(string state, double progress, string expected)
    {
        _torrents = $"[{Torrent(Hash, state, progress)}]";
        var status = await CreateDownloader().GetStatusAsync(Hash);
        Assert.Equal(expected, status.Status);
        Assert.Equal("/downloads/completed/x", status.OutputPath);
    }

    [Fact]
    public async Task Pause_uses_the_old_name_when_the_new_one_is_missing()
    {
        await CreateClient().PauseAsync(Hash);
        Assert.Equal(["/api/v2/torrents/stop", "/api/v2/torrents/pause"], _posts);
    }

    [Fact]
    public async Task Expired_session_signs_in_again()
    {
        var client = CreateClient();
        await client.ListTorrentsAsync();
        _expired = true;
        await client.ListTorrentsAsync();
        await client.ListTorrentsAsync();
        Assert.Equal(2, _logins);
    }

    private static string Torrent(string hash, string state, double progress) =>
        $$"""{"hash":"{{hash}}","name":"x","state":"{{state}}","progress":{{progress.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"size":10,"content_path":"/downloads/completed/x","save_path":"/downloads/completed"}""";

    private TorrentDownloader CreateDownloader() => new(new TorrentBot.Integrations.Fakes.FakeJackettClient(), CreateClient());

    private QBittorrentClient CreateClient() => new(new HttpClient(new Handler(Respond)), "http://qbit", "admin", "x");

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/auth/login"))
        {
            _logins++;
            _expired = false;
            return Text("Ok.");
        }
        if (_expired) return new HttpResponseMessage(HttpStatusCode.Forbidden);
        if (path.EndsWith("/torrents/info")) return Text(_torrents);
        if (path.EndsWith("/torrents/add")) _torrents = _afterAdd!;
        else _posts.Add(path);
        return path.EndsWith("/stop") ? new HttpResponseMessage(HttpStatusCode.NotFound) : Text("Ok.");
    }

    private static HttpResponseMessage Text(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(respond(request));
    }
}
