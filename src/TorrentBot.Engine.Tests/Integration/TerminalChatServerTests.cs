using System.Net;
using System.Net.Sockets;
using System.Text;
using TorrentBot.Acl;
using TorrentBot.Adapters.Telegram.Sdk;
using TorrentBot.Adapters.Telegram.Terminal;
using TorrentBot.Bootstrap;
using TorrentBot.Engine.Jobs;

namespace TorrentBot.Engine.Tests.Integration;

[Collection("FullStack")]
public sealed class TerminalChatServerTests : IAsyncLifetime
{
    private readonly string _files = Path.Combine(Path.GetTempPath(), $"homelynx-chat-{Guid.NewGuid():N}");
    private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(60));
    private readonly EngineHost _engine = EngineBootstrap.Create();
    private TerminalMessenger _messenger = null!;
    private TerminalChatServer _server = null!;
    private Task _running = null!;

    public async Task InitializeAsync()
    {
        await _engine.StartAsync();
        _messenger = new TerminalMessenger(_files);
        _server = new TerminalChatServer(
            new TelegramProductionAdapter(_engine, _messenger, new AclService()),
            _messenger,
            new TerminalChatOptions("sekret", "cli-user", IPAddress.Loopback, 0, _files));
        _server.Start();
        _running = _server.RunAsync(_stop.Token);
    }

    public async Task DisposeAsync()
    {
        _stop.Cancel();
        await _running;
        await _engine.StopAsync();
        if (Directory.Exists(_files)) Directory.Delete(_files, recursive: true);
    }

    [Fact]
    public async Task Runs_a_slash_command_after_login()
    {
        using var client = await LogInAsync();
        await client.SendAsync("/ping");
        await client.ReadUntilAsync("pong");
    }

    [Fact]
    public async Task Wrong_password_gives_no_access()
    {
        using var client = await Client.ConnectAsync(_server.Port, _stop.Token);
        for (var attempt = 0; attempt < 3; attempt++) await client.SendAsync("zle");
        await client.SendAsync("/ping");
        var output = await client.ReadToEndAsync();
        Assert.DoesNotContain("homeLinks", output);
        Assert.DoesNotContain("pong", output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Numbered_choice_presses_the_button()
    {
        using var client = await LogInAsync();
        await client.SendAsync("https://www.youtube.com/watch?v=JXXbMDSl4dA");
        await client.ReadUntilAsync("#2  MP4");
        await client.SendAsync("#2");
        await client.ReadUntilAsync("1080p");
        await client.SendAsync("#99");
        await client.ReadUntilAsync("Nie ma przycisku #99");
    }

    [Fact]
    public async Task Download_finished_while_disconnected_is_shown_at_login()
    {
        Directory.CreateDirectory(_files);
        var path = Path.Combine(_files, "film.mp4");
        await File.WriteAllBytesAsync(path, new byte[16]);
        new ChatCompletionNotifier(null, _messenger).Notify(
            new DownloadCompletedEvent("job", "film", "media", "cli-user", "-1", path, "mp4"));

        using var client = await LogInAsync();
        await client.ReadUntilAsync(path);
        Assert.False(Directory.Exists(_messenger.Outbox));
    }

    [Fact]
    public async Task Attachment_cannot_leave_the_inbox()
    {
        Directory.CreateDirectory(_messenger.Inbox);
        await File.WriteAllTextAsync(Path.Combine(_files, "secret.mid"), "x");
        await Assert.ThrowsAsync<FileNotFoundException>(() => _messenger.DownloadFileAsync("../secret.mid"));
    }

    [Fact]
    public async Task Confirm_button_clears_history_without_a_second_command()
    {
        using var client = await LogInAsync();
        await client.SendAsync("/clear_history");
        await client.ReadUntilAsync("#1  Potwierdź");
        await client.SendAsync("#1");
        await client.ReadUntilAsync("zakończonych wpisów z historii");
    }

    [Fact]
    public async Task Session_handles_negotiation_line_endings_and_backspace()
    {
        var (lines, sent) = await RunAsync([255, 251, 39, .. "zażó"u8, 127, .. "ół\r\0"u8, 255, 250, 31, 0, 80, 0, 24, 255, 240, .. "b\r\nc\n"u8]);
        Assert.Equal(["zażół", "b", "c"], lines);
        Assert.Empty(sent);
    }

    [Fact]
    public async Task Typed_text_is_echoed_after_the_client_agrees()
    {
        var (lines, sent) = await RunAsync([255, 253, 1, .. "/px"u8, 8, .. "ing\r\n"u8]);
        Assert.Equal(["/ping"], lines);
        Assert.StartsWith("/px\b \bing\r\n", sent);
    }

    [Fact]
    public async Task Arrow_up_recalls_the_previous_line()
    {
        var (lines, _) = await RunAsync([255, 253, 1, .. "/jobs\r\n"u8, .. "\u001b[A\r\n"u8, .. "\u001b[Cx\r\n"u8]);
        Assert.Equal(["/jobs", "/jobs", "x"], lines);
    }

    [Fact]
    public async Task Windows_console_input_is_understood()
    {
        // "żółć" in code page 852, with one correction.
        var (lines, _) = await RunAsync([0xBE, 0xA2, 0x88, 0x88, 8, 0x86, 13, 10]);
        Assert.Equal(["żółć"], lines);
    }

    [Fact]
    public async Task Windows_client_gets_plain_letters_and_keeps_its_unfinished_line()
    {
        var output = new MemoryStream();
        var input = new System.IO.Pipelines.Pipe();
        var session = new TelnetSession(input.Reader.AsStream(), output);
        var reading = session.ReadLineAsync("> ", masked: false, _stop.Token);
        await input.Writer.WriteAsync((byte[])[255, 253, 1, 255, 250, 24, 0, .. "ANSI"u8, 255, 240, .. "/sea"u8]);
        while (!Encoding.UTF8.GetString(output.ToArray()).EndsWith("/sea")) await Task.Delay(10, _stop.Token);

        await session.WriteAsync("📎 Zażółć — gotowe\u001b[2J", default);
        await input.Writer.WriteAsync("rch\r\n"u8.ToArray());

        Assert.Equal("/search", await reading);
        Assert.Equal("/sea\r\u001b[JZazolc - gotowe[2J\r\n> /search\r\n", Encoding.UTF8.GetString(output.ToArray()));
    }

    private static async Task<(List<string> Lines, string Sent)> RunAsync(byte[] input)
    {
        var output = new MemoryStream();
        var session = new TelnetSession(new MemoryStream(input), output);
        var lines = new List<string>();
        while (await session.ReadLineAsync(string.Empty, masked: false, default) is { } line) lines.Add(line);
        return (lines, Encoding.UTF8.GetString(output.ToArray()));
    }

    private async Task<Client> LogInAsync()
    {
        var client = await Client.ConnectAsync(_server.Port, _stop.Token);
        await client.SendAsync("sekret");
        await client.ReadUntilAsync("homeLinks");
        return client;
    }

    private sealed class Client(TcpClient tcp, CancellationToken ct) : IDisposable
    {
        private readonly StringBuilder _seen = new();
        private readonly byte[] _buffer = new byte[4096];

        public static async Task<Client> ConnectAsync(int port, CancellationToken ct)
        {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port, ct);
            return new Client(tcp, ct);
        }

        public Task SendAsync(string line) => tcp.GetStream().WriteAsync(Encoding.UTF8.GetBytes(line + "\r\n"), ct).AsTask();

        public async Task ReadUntilAsync(string expected)
        {
            while (!_seen.ToString().Contains(expected, StringComparison.OrdinalIgnoreCase))
                if (!await ReadAsync()) Assert.Fail($"Disconnected before '{expected}': {_seen}");
        }

        public async Task<string> ReadToEndAsync()
        {
            try { while (await ReadAsync()) { } }
            catch (IOException) { }
            return _seen.ToString();
        }

        private async Task<bool> ReadAsync()
        {
            var count = await tcp.GetStream().ReadAsync(_buffer, ct);
            _seen.Append(Encoding.UTF8.GetString(_buffer, 0, count));
            return count > 0;
        }

        public void Dispose() => tcp.Dispose();
    }
}
