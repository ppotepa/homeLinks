using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using TorrentBot.Adapters.Telegram.Sdk;
using TorrentBot.Engine.Files;

namespace TorrentBot.Adapters.Telegram.Terminal;

public sealed record TerminalChatOptions(string Password, string UserId, IPAddress Bind, int Port, string FilesDirectory)
{
    /// <summary>Returns null when no password is set, which leaves the terminal chat off.</summary>
    public static TerminalChatOptions? FromEnvironment()
    {
        var password = Environment.GetEnvironmentVariable("TORRENTBOT_CHAT_PASSWORD");
        if (string.IsNullOrWhiteSpace(password)) return null;
        return new TerminalChatOptions(
            password.Trim(),
            Read("TORRENTBOT_CHAT_USER", "cli-user"),
            IPAddress.Parse(Read("TORRENTBOT_CHAT_BIND", "127.0.0.1")),
            int.Parse(Read("TORRENTBOT_CHAT_PORT", "2323")),
            Read("TORRENTBOT_CHAT_FILES", "./data/chat"));
    }

    private static string Read(string name, string fallback) =>
        Environment.GetEnvironmentVariable(name) is { } value && !string.IsNullOrWhiteSpace(value) ? value.Trim() : fallback;
}

/// <summary>Password-protected telnet chat that feeds typed lines to the Telegram adapter.</summary>
public sealed class TerminalChatServer(TelegramProductionAdapter adapter, TerminalMessenger messenger, TerminalChatOptions options, RecentFiles? recentFiles = null)
{
    private const string Hint = "#N wybiera przycisk, /files pokazuje pliki, /upload wysyła plik, /quit kończy.";
    private readonly TcpListener _listener = new(options.Bind, options.Port);
    private readonly SemaphoreSlim _connections = new(8, 8);
    private readonly SemaphoreSlim _commands = new(8, 8);

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public void Start() => _listener.Start();

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                if (_connections.Wait(0)) _ = ServeAsync(client, ct);
                else client.Dispose();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            _listener.Stop();
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                await using var stream = client.GetStream();
                var session = new TelnetSession(stream, stream, UseReachableAddress(client));
                if (!await LogInAsync(session, ct).ConfigureAwait(false)) return;

                await session.WriteAsync($"homeLinks. /help pokazuje polecenia. {Hint}", ct).ConfigureAwait(false);
                await ChatAsync(session, ct).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"[chat] session failed: {exception}");
        }
        finally
        {
            _connections.Release();
        }
    }

    /// <summary>
    /// Links are written with the first configured address. A client from another network, such as a VPN,
    /// gets the address that shares the longest prefix with its own.
    /// </summary>
    private Func<string, string>? UseReachableAddress(TcpClient client)
    {
        if (messenger.Links is not { BaseUrls.Count: > 1 } links || client.Client.RemoteEndPoint is not IPEndPoint remote) return null;
        var from = remote.Address.MapToIPv4().GetAddressBytes();
        var best = links.BaseUrls.MaxBy(url => IPAddress.TryParse(new Uri(url).Host, out var address)
            ? address.MapToIPv4().GetAddressBytes().Zip(from).TakeWhile(pair => pair.First == pair.Second).Count()
            : 0)!;
        return best == links.BaseUrls[0] ? null : text => text.Replace(links.BaseUrls[0] + "/", best + "/");
    }

    private async Task<bool> LogInAsync(TelnetSession session, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(options.Password));
        session.Negotiate();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var password = await session.ReadLineAsync("Haslo: ", masked: true, timeout.Token).ConfigureAwait(false);
            if (password is null) return false;
            if (CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(Encoding.UTF8.GetBytes(password)))) return true;

            await Task.Delay(TimeSpan.FromSeconds(1), timeout.Token).ConfigureAwait(false);
            await session.WriteAsync("Nieprawidłowe hasło.", timeout.Token).ConfigureAwait(false);
        }
        return false;
    }

    private async Task ChatAsync(TelnetSession session, CancellationToken ct)
    {
        var channel = messenger.Attach();
        var output = PumpAsync(session, channel.Reader, ct);
        try
        {
            while (await session.ReadLineAsync("> ", masked: false, ct).ConfigureAwait(false) is { } line)
            {
                line = line.Trim();
                if (line.Length == 0) continue;
                if (line is "/quit" or "/exit") break;
                if (!TryMap(line, out var update, out var error))
                {
                    channel.Writer.TryWrite(error);
                    continue;
                }

                // Like Telegram updates, commands do not wait for each other and outlive the connection.
                _ = DispatchAsync(update, ct);
            }
        }
        finally
        {
            messenger.Detach(channel);
            await output.ConfigureAwait(false);
        }
    }

    private bool TryMap(string line, out TelegramUpdate update, out string error)
    {
        update = new TelegramUpdate(TerminalMessenger.ChatId, options.UserId, line);
        error = string.Empty;
        if (line[0] == '#')
        {
            if (!long.TryParse(line[1..], out var number) || !messenger.TryGetButton(number, out var button))
            {
                error = $"Nie ma przycisku {line}.";
                return false;
            }
            update = update with { Text = null, CallbackData = button.CallbackData, MessageId = button.MessageId };
            return true;
        }

        var parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts[0] != "/attach") return true;

        var name = parts.Length > 1 ? Path.GetFileName(parts[1]) : string.Empty;
        var path = int.TryParse(name, out var listed) ? recentFiles?.Get(options.UserId, listed) : Path.Combine(messenger.Inbox, name);
        if (!File.Exists(path))
        {
            error = "Użycie: /attach NUMER [polecenie]. Plik wyślesz przez /upload, a numer pokaże /files.";
            return false;
        }
        update = update with
        {
            Text = parts.Length > 2 ? parts[2] : "/chiptune",
            Attachment = new TelegramAttachment(messenger.RegisterAttachment(path), Path.GetFileName(path))
        };
        return true;
    }

    private async Task DispatchAsync(TelegramUpdate update, CancellationToken ct)
    {
        try
        {
            await _commands.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var progress = messenger.Reserve();
                var command = adapter.HandleMappedUpdateAsync(update with { MessageId = update.MessageId ?? progress }, progress, ct);
                if (await Task.WhenAny(command, Task.Delay(1000, ct)).ConfigureAwait(false) != command) messenger.Post("Pracuję...");
                await command.ConfigureAwait(false);
            }
            finally
            {
                _commands.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"[chat] command failed: {exception}");
            await messenger.SendTextAsync(update.ChatId, $"Błąd: {exception.Message}", ct: CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async Task PumpAsync(TelnetSession session, ChannelReader<string> messages, CancellationToken ct)
    {
        try
        {
            await foreach (var message in messages.ReadAllAsync(ct).ConfigureAwait(false))
                await session.WriteAsync(message, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }
}
