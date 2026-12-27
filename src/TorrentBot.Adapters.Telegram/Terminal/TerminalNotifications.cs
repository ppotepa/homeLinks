using TorrentBot.Contracts.Jobs;
using TorrentBot.Engine;
using TorrentBot.Engine.Files;
using TorrentBot.Engine.Jobs;

namespace TorrentBot.Adapters.Telegram.Terminal;

/// <summary>Tells the terminal chat how its downloads are doing and where the finished files are.</summary>
public sealed class TerminalNotifications(TerminalMessenger terminal)
{
    /// <summary>A terminal bell at the start of a message; the only control character a session lets through.</summary>
    public const string Bell = "\a";

    public void Notify(DownloadCompletedEvent completed)
    {
        try
        {
            terminal.Post(Describe(completed));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine($"[chat] completion message failed: {exception.Message}");
            terminal.Post($"{Bell}Pobieranie zakończone, ale nie udało się przygotować linku: {completed.ArtifactPath}");
        }
    }

    /// <summary>Announces each quarter of progress for this chat's running jobs.</summary>
    public async Task WatchProgressAsync(IEngine engine, CancellationToken ct)
    {
        var announced = new Dictionary<string, int>(StringComparer.Ordinal);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var running = engine.ListJobs()
                    .Where(job => job.Status == JobStatus.Running && job.Metadata?.GetValueOrDefault("ChatId") == TerminalMessenger.ChatId.ToString())
                    .ToList();
                foreach (var gone in announced.Keys.Except(running.Select(job => job.Id)).ToList()) announced.Remove(gone);
                foreach (var job in running)
                {
                    // A job that finishes within seconds only gets its completion message.
                    if (DateTimeOffset.UtcNow - job.CreatedAt < TimeSpan.FromSeconds(10)) continue;
                    var quarter = Math.Min((int)(job.Progress * 4), 3);
                    if (quarter <= announced.GetValueOrDefault(job.Id)) continue;
                    announced[job.Id] = quarter;
                    terminal.Post($"⏳ {quarter * 25}%  {NameOf(job)}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (InvalidOperationException) when (!engine.IsRunning) { }
    }

    private string Describe(DownloadCompletedEvent completed)
    {
        var artifact = completed.ArtifactPath;
        if (string.IsNullOrWhiteSpace(artifact) || !Path.Exists(artifact))
        {
            return !string.IsNullOrWhiteSpace(completed.Error)
                ? $"{Bell}❌ Pobieranie nie powiodło się:\n{completed.Error.Trim()}"
                : $"{Bell}✅ Pobieranie zakończone.{(artifact is null ? string.Empty : $" Plik: {artifact}")}";
        }

        var files = new List<string> { artifact };
        files.AddRange(FindSubtitles(artifact));
        var text = $"{Bell}✅ Gotowe: {Path.GetFileName(artifact)}\n{string.Join('\n', files.Select(terminal.DescribeFile))}";
        if (!string.IsNullOrWhiteSpace(completed.SummaryPath) && File.Exists(completed.SummaryPath))
        {
            text += $"\n\nStreszczenie:\n\n{File.ReadAllText(completed.SummaryPath).Trim()}\n\n{terminal.DescribeFile(completed.SummaryPath)}";
        }
        else if (!string.IsNullOrWhiteSpace(completed.SummaryError))
        {
            text += $"\n\nBrak streszczenia: {completed.SummaryError}";
        }
        return text;
    }

    /// <summary>Subtitles are saved beside the media file as "name.language.srt".</summary>
    private static IEnumerable<string> FindSubtitles(string artifact)
    {
        if (!File.Exists(artifact) || Path.GetExtension(artifact).Equals(".srt", StringComparison.OrdinalIgnoreCase)) return [];
        var prefix = Path.GetFileNameWithoutExtension(artifact) + ".";
        return Directory.EnumerateFiles(Path.GetDirectoryName(artifact)!)
            .Where(path => Path.GetFileName(path).StartsWith(prefix, StringComparison.Ordinal) && path.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal);
    }

    private static string NameOf(Job job) =>
        job.Metadata?.GetValueOrDefault("Name") is { Length: > 0 } name ? name : job.Type.EndsWith("torrent") ? "torrent" : "pobieranie";
}
