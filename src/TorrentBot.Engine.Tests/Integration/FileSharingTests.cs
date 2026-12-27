using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Builder;
using TorrentBot.Adapters.Telegram;
using TorrentBot.Adapters.Telegram.Host;
using TorrentBot.Adapters.Telegram.Sdk;
using TorrentBot.Adapters.Telegram.Terminal;
using TorrentBot.Bootstrap;
using TorrentBot.Engine.Files;
using TorrentBot.Engine.Jobs;
using TorrentBot.Plugins.Tools;

namespace TorrentBot.Engine.Tests.Integration;

[Collection("FullStack")]
public sealed class FileSharingTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"homelynx-files-{Guid.NewGuid():N}");
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false });
    private readonly List<string> _uploaded = [];
    private string _media = null!;
    private string _url = null!;
    private FileLinks _links = null!;
    private WebApplication _app = null!;

    public async Task InitializeAsync()
    {
        _media = Directory.CreateDirectory(Path.Combine(_root, "media")).FullName;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            _url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
        }
        _links = new FileLinks(Path.Combine(_root, "links.db"), [_url, "http://10.9.8.7:1"], [_media]);
        _app = FileShareServer.Create(_url, _links, path => { _uploaded.Add(path); return Task.CompletedTask; });
        await _app.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        _http.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Video_link_opens_in_the_browser_and_supports_seeking()
    {
        var link = _links.Create(Write("Zażółć film [720p].mp4", "0123456789"));
        Assert.EndsWith("/Zazolc-film-720p.mp4", link);

        var request = new HttpRequestMessage(HttpMethod.Get, link) { Headers = { Range = new RangeHeaderValue(2, 4) } };
        var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal("234", await response.Content.ReadAsStringAsync());
        Assert.Equal("video/mp4", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("inline", response.Content.Headers.ContentDisposition!.DispositionType);
    }

    [Fact]
    public async Task Html_file_is_downloaded_instead_of_opened()
    {
        var response = await _http.GetAsync(_links.Create(Write("strona.html", "<script>")));
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
    }

    [Fact]
    public async Task Unknown_code_and_file_outside_the_library_are_refused()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"{_url}/f/abc/film.mp4")).StatusCode);
        var secret = Path.Combine(_root, "secret.txt");
        await File.WriteAllTextAsync(secret, "x");
        Assert.Throws<InvalidOperationException>(() => _links.Create(secret));
    }

    [Fact]
    public async Task Folder_link_lists_files_but_does_not_lead_out_of_the_folder()
    {
        Write("inne.txt", "x");
        Write("serial/s1/a b.txt", "odcinek");
        Directory.CreateSymbolicLink(Path.Combine(_media, "serial", "skrot"), _root);
        var link = _links.Create(Path.Combine(_media, "serial"));

        Assert.Contains("s1/", await _http.GetStringAsync(link));
        Assert.Contains("a%20b.txt", await _http.GetStringAsync(link + "s1/"));
        Assert.Equal("odcinek", await _http.GetStringAsync(link + "s1/a%20b.txt"));
        Assert.EndsWith("/s1/", (await _http.GetAsync(link + "s1")).Headers.Location!.ToString());
        foreach (var path in new[] { "%2e%2e/inne.txt", "..%2finne.txt", "skrot/", "%2fetc%2fpasswd" })
            Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync(link + path)).StatusCode);
    }

    [Fact]
    public async Task Upload_keeps_existing_files_and_stays_in_its_folder()
    {
        var folder = Path.Combine(_media, "uploads");
        var page = _links.CreateUpload(folder);
        Assert.Contains("Przeciągnij pliki", await _http.GetStringAsync(page));
        foreach (var content in new[] { "pierwszy", "drugi" })
            Assert.Equal(HttpStatusCode.OK, (await _http.PostAsync($"{page}?name=..%2F..%2Fnuty.mid", new StringContent(content))).StatusCode);

        Assert.Equal(["nuty (2).mid", "nuty.mid"], Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal("pierwszy", await File.ReadAllTextAsync(Path.Combine(folder, "nuty.mid")));
        Assert.Equal(2, _uploaded.Count);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.PostAsync($"{_url}/u/abc?name=a.txt", new StringContent("x"))).StatusCode);
    }

    [Fact]
    public async Task Finished_clip_is_announced_with_links_to_video_subtitles_and_summary()
    {
        var clip = Write("klip.mp4", "wideo");
        Write("klip.en.srt", "napisy");
        Write("klip2.en.srt", "obce");
        var summary = Write("klip.summary.txt", "O czym to jest.");
        var messenger = new TerminalMessenger(Path.Combine(_root, "chat"), _links);
        new ChatCompletionNotifier(null, messenger).Notify(
            new DownloadCompletedEvent("job", "klip", "media", "cli-user", "-1", clip, "mp4", SummaryPath: summary));

        // Read by a new instance: missed messages survive a restart.
        Assert.True(new TerminalMessenger(Path.Combine(_root, "chat"), _links).Attach().Reader.TryRead(out var message));
        Assert.StartsWith("\a✅ Gotowe: klip.mp4", message);
        Assert.Contains("O czym to jest.", message);
        Assert.DoesNotContain("klip2", message);
        var urls = message!.Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith("http")).ToArray();
        Assert.Equal(3, urls.Length);
        Assert.Equal("napisy", await _http.GetStringAsync(urls[1]));
    }

    [Fact]
    public async Task Failed_download_is_announced()
    {
        var messenger = new TerminalMessenger(Path.Combine(_root, "chat"), _links);
        new ChatCompletionNotifier(null, messenger).Notify(
            new DownloadCompletedEvent("job", "klip", "media", "cli-user", "-1", null, "mp4", Error: "Brak napisów"));
        Assert.Contains("Brak napisów", await messenger.Attach().Reader.ReadAsync());
    }

    [Fact]
    public async Task Listed_files_are_used_by_number()
    {
        Write("Mój film.mp4", "wideo");
        var (engine, restore) = await StartEngineAsync();
        try
        {
            var messenger = new RecordingTelegramMessenger();
            var adapter = new TelegramProductionAdapter(engine, messenger, new TorrentBot.Acl.AclService());
            async Task<string> Run(string text)
            {
                await adapter.HandleMappedUpdateAsync(new TelegramUpdate(-1, "cli-user", text, MessageId: 1), 1, default);
                return messenger.Edited.Last().Text;
            }

            Assert.Contains("Nie ma numeru 1", await Run("/link 1"));
            Assert.Contains("1.", await Run("/files film"));
            var link = (await Run("/link 1")).Split('\n').Single(line => line.Contains("http")).Trim();
            Assert.Equal("wideo", await _http.GetStringAsync(link));
            Assert.Contains($"{_url}/u/", await Run("/upload"));
            // The name contains a space; reaching the option check proves the file was found.
            Assert.Contains("Użycie: /gif", await Run("/gif Mój film.mp4 0:01"));
            Assert.Contains("Nie ma takiego pliku", await Run("/gif brak.mp4 0:01 0:02"));
        }
        finally
        {
            await engine.StopAsync();
            restore();
        }
    }

    [Fact]
    public async Task Due_reminder_is_delivered_once()
    {
        var store = new ToolsStore(Path.Combine(_root, "tools.db"));
        await store.AddReminder("cli-user", "herbata", DateTimeOffset.UtcNow.AddSeconds(-1));
        await store.AddReminder("cli-user", "jutro", DateTimeOffset.UtcNow.AddDays(1));
        await store.AddReminder("nieznany", "czeka", DateTimeOffset.UtcNow.AddSeconds(-1));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var delivered = new List<string>();
        await new ReminderMonitor(store).RunAsync(reminder =>
        {
            if (reminder.UserId != "cli-user") return Task.FromResult(false);
            delivered.Add(reminder.Describe());
            return Task.FromResult(true);
        }, stop.Token);

        Assert.Equal(["⏰ Przypomnienie: herbata"], delivered);
        Assert.Equal("czeka", Assert.Single(await store.DueReminders(DateTimeOffset.UtcNow)).Body);
    }

    private async Task<(EngineHost Engine, Action Restore)> StartEngineAsync()
    {
        var variables = new Dictionary<string, string>
        {
            ["TORRENTBOT_MEDIA_ROOT"] = _media,
            ["TORRENTBOT_CHAT_FILES"] = Path.Combine(_root, "chat"),
            ["TORRENTBOT_TOOLS_DB"] = Path.Combine(_root, "tools.db"),
            ["HOMELYNX_FILES_URLS"] = _url
        };
        var previous = variables.Keys.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        foreach (var (name, value) in variables) Environment.SetEnvironmentVariable(name, value);
        // The engine opens its own link store, so point it at the one the server reads.
        Directory.CreateDirectory(Path.Combine(_root, "chat"));
        File.CreateSymbolicLink(Path.Combine(_root, "chat", "links.db"), Path.Combine(_root, "links.db"));
        var engine = EngineBootstrap.Create();
        await engine.StartAsync();
        return (engine, () => { foreach (var (name, value) in previous) Environment.SetEnvironmentVariable(name, value); });
    }

    private string Write(string name, string content)
    {
        var path = Path.Combine(_media, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }
}
