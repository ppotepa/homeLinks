using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using TorrentBot.Adapters.Telegram.Sdk;
using TorrentBot.Engine.Files;

namespace TorrentBot.Adapters.Telegram.Terminal;

/// <summary>
/// Shows the messages the Telegram adapter would send on connected terminals.
/// Buttons become numbered choices and files become web links.
/// </summary>
public sealed class TerminalMessenger : ITelegramMessenger
{
    /// <summary>Chat id of the terminal conversation. Telegram never issues it.</summary>
    public const long ChatId = -1;

    private const int MaxRemembered = 500;
    private readonly object _gate = new();
    private readonly List<Channel<string>> _sessions = [];
    private readonly Queue<string> _backlog;
    private readonly Dictionary<string, string> _attachments = [];
    private readonly SortedDictionary<long, TerminalButton> _buttons = [];
    private readonly SortedDictionary<long, string> _texts = [];
    private readonly string _filesDirectory;
    private readonly string _backlogFile;
    private readonly FileLinks? _links;
    private long _lastMessageId;
    private long _lastButton;

    public TerminalMessenger(string filesDirectory, FileLinks? links = null)
    {
        _filesDirectory = Path.GetFullPath(filesDirectory);
        _backlogFile = Path.Combine(_filesDirectory, "missed-messages.json");
        _links = links;
        _backlog = LoadBacklog();
    }

    public FileLinks? Links => _links;

    public string Inbox => Path.Combine(_filesDirectory, "inbox");
    public string Outbox => Path.Combine(_filesDirectory, "outbox");

    /// <summary>Starts receiving messages, beginning with those sent while nobody was connected.</summary>
    public Channel<string> Attach()
    {
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(1000)
        {
            FullMode = BoundedChannelFullMode.DropOldest
        });
        lock (_gate)
        {
            if (_backlog.Count > 0)
            {
                while (_backlog.TryDequeue(out var missed)) channel.Writer.TryWrite(missed);
                SaveBacklog();
            }
            _sessions.Add(channel);
        }
        return channel;
    }

    public void Detach(Channel<string> channel)
    {
        lock (_gate) _sessions.Remove(channel);
        channel.Writer.TryComplete();
    }

    public bool TryGetButton(long number, out TerminalButton button)
    {
        lock (_gate) return _buttons.TryGetValue(number, out button!);
    }

    /// <summary>Allows one file to be read as an attachment and returns its id.</summary>
    public string RegisterAttachment(string path)
    {
        var id = Guid.NewGuid().ToString("N");
        lock (_gate) _attachments[id] = path;
        return id;
    }

    /// <summary>Reserves a message that stays invisible until it is edited.</summary>
    public long Reserve()
    {
        lock (_gate) return ++_lastMessageId;
    }

    public void Post(string text)
    {
        lock (_gate) Publish(text);
    }

    /// <summary>Describes a file with its size and link, or its path when links are off.</summary>
    public string DescribeFile(string path)
    {
        var details = Directory.Exists(path) ? "folder" : RecentFiles.FormatSize(new FileInfo(path).Length);
        return $"📎 {Path.GetFileName(path)} ({details})\n   {_links?.Create(path) ?? path}";
    }

    public Task<long> SendTextAsync(long chatId, string text, IReadOnlyList<TelegramInlineButton>? buttons = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var id = ++_lastMessageId;
            Remember(_texts, id, text);
            Publish(text + FormatButtons(id, buttons));
            return Task.FromResult(id);
        }
    }

    public Task EditTextAsync(long chatId, long messageId, string text, IReadOnlyList<TelegramInlineButton>? buttons = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            // A terminal cannot rewrite a message, so growing progress text only prints its new lines.
            var addition = _texts.TryGetValue(messageId, out var previous) ? NewLines(previous, text) : text;
            Remember(_texts, messageId, text);
            var output = addition + FormatButtons(messageId, buttons);
            if (output.Length > 0) Publish(output);
        }
        return Task.CompletedTask;
    }

    public Task AnswerCallbackAsync(string callbackQueryId, string? text = null, CancellationToken ct = default) => Task.CompletedTask;

    public Task SendPhotoAsync(long chatId, byte[] content, string fileName, CancellationToken ct = default) => SaveAsync(new MemoryStream(content), fileName, ct);
    public Task SendDocumentAsync(long chatId, byte[] content, string fileName, CancellationToken ct = default) => SaveAsync(new MemoryStream(content), fileName, ct);
    public Task SendAudioAsync(long chatId, Stream content, string fileName, CancellationToken ct = default) => SaveAsync(content, fileName, ct);
    public Task SendVideoAsync(long chatId, Stream content, string fileName, CancellationToken ct = default) => SaveAsync(content, fileName, ct);
    public Task SendDocumentAsync(long chatId, Stream content, string fileName, CancellationToken ct = default) => SaveAsync(content, fileName, ct);

    /// <summary>Reads a file registered as an attachment; no other file is reachable.</summary>
    public Task<byte[]> DownloadFileAsync(string fileId, CancellationToken ct = default)
    {
        string? path;
        lock (_gate) _attachments.Remove(fileId, out path);
        return path is null ? throw new FileNotFoundException("Nie ma takiego załącznika.") : File.ReadAllBytesAsync(path, ct);
    }

    private async Task SaveAsync(Stream content, string fileName, CancellationToken ct)
    {
        // Finished downloads already are in the media library; do not store them twice.
        var path = (content as FileStream)?.Name;
        if (path is null)
        {
            Directory.CreateDirectory(Outbox);
            // Links to generated files expire after 7 days, so older files are of no use.
            foreach (var old in new DirectoryInfo(Outbox).EnumerateFiles().Where(file => file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-8))) old.Delete();
            path = Path.Combine(Outbox, $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Path.GetFileName(fileName)}");
            await using var file = new FileStream(path, FileMode.CreateNew);
            await content.CopyToAsync(file, ct).ConfigureAwait(false);
        }
        Post(DescribeFile(path));
    }

    private string FormatButtons(long messageId, IReadOnlyList<TelegramInlineButton>? buttons)
    {
        if (buttons is not { Count: > 0 }) return string.Empty;
        var result = new StringBuilder();
        foreach (var button in buttons)
        {
            Remember(_buttons, ++_lastButton, new TerminalButton(button.CallbackData, messageId));
            result.Append($"\n  #{_lastButton}  {button.Text}");
        }
        return result.ToString();
    }

    private void Publish(string text)
    {
        if (_sessions.Count > 0)
        {
            foreach (var session in _sessions) session.Writer.TryWrite(text);
            return;
        }
        _backlog.Enqueue(text);
        if (_backlog.Count > MaxRemembered) _backlog.Dequeue();
        SaveBacklog();
    }

    private Queue<string> LoadBacklog()
    {
        try
        {
            return File.Exists(_backlogFile)
                ? new Queue<string>(JsonSerializer.Deserialize<string[]>(File.ReadAllText(_backlogFile)) ?? [])
                : new Queue<string>();
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            Console.Error.WriteLine($"[chat] missed messages could not be read: {exception.Message}");
            return new Queue<string>();
        }
    }

    private void SaveBacklog()
    {
        try
        {
            Directory.CreateDirectory(_filesDirectory);
            File.WriteAllText(_backlogFile, JsonSerializer.Serialize(_backlog));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The messages stay in memory; only a restart would lose them.
            Console.Error.WriteLine($"[chat] missed messages could not be saved: {exception.Message}");
        }
    }

    private static void Remember<T>(SortedDictionary<long, T> items, long id, T value)
    {
        items[id] = value;
        if (items.Count > MaxRemembered) items.Remove(items.Keys.First());
    }

    private static string NewLines(string previous, string text)
    {
        if (text == previous) return string.Empty;
        var before = previous.Split('\n');
        var after = text.Split('\n');
        var same = 0;
        while (same < before.Length && same < after.Length && before[same] == after[same]) same++;
        return string.Join('\n', after.Skip(same));
    }
}

public sealed record TerminalButton(string CallbackData, long MessageId);
