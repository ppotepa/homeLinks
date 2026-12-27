using System.Diagnostics;
using System.Globalization;
using TorrentBot.Contracts.Health;

namespace TorrentBot.Plugins.Downloads.Downloaders;

/// <summary>
/// Optional text summary of the subtitles, written by an OpenCode model. A
/// failed summary never fails the download: the subtitles are still delivered
/// and the user is told why the summary is missing.
/// </summary>
public sealed partial class MediaDownloader
{
    private const int SummarizerEmptyExitCode = 3;
    private const int SummarizerRefusedExitCode = 5;

    private readonly SummarySettings _summary;
    private string? _lastSummaryResult;

    private sealed record SummaryOutcome(string? Path, string? Error);

    private static string ParseSummaryMode(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        null or "" or "normal" => "normal",
        "smart" => "smart",
        _ => throw new ArgumentException("Tryb streszczenia musi być normal albo smart.")
    };

    private static string? ParseSummaryLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return null;
        if (!System.Text.RegularExpressions.Regex.IsMatch(language, @"^[a-zA-Z]{2,3}(-[a-zA-Z]{2,8})?$"))
            throw new ArgumentException("Język streszczenia musi być kodem, np. pl lub en.");
        return language.ToLowerInvariant();
    }

    private DownloadTicket StartSavedSummary(DownloadStartRequest request)
    {
        var name = request.SourceFile!;
        // A bare name is looked up in the shared subtitle library.
        // A full path comes from a numbered list and has to stay inside the library.
        var listed = Path.IsPathRooted(name)
            && Path.GetFullPath(name).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_outputRoot)) + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        if ((name != Path.GetFileName(name) && !listed) || !name.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Podaj dokładną nazwę pliku SRT z subtitles/Online.");
        var file = Path.Combine(_outputRoot, "subtitles", "Online", name);
        if (!File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
            throw new ArgumentException("Nie znaleziono pliku SRT w bibliotece.");
        double offset = 0;
        if (request.SummaryOffset is not null)
        {
            if (!TryParseTimestamp(request.SummaryOffset, out var time) || time < TimeSpan.Zero)
                throw new ArgumentException("Podaj poprawny offset, np. offset=1:00.");
            offset = time.TotalSeconds;
        }
        var id = $"media-{Guid.NewGuid():N}";
        var title = Path.GetFileNameWithoutExtension(name);
        var entry = new MediaEntry(id, title, "", "subtitles", "srt", null,
            new SubtitleOptions("all", false, Summary: true), null, request.OwnerUserId ?? "unknown",
            "queued", 0, 0, 0, null, new CancellationTokenSource())
        {
            SavedSubtitlePath = file,
            SummaryMode = ParseSummaryMode(request.SummaryMode),
            SummaryLanguage = ParseSummaryLanguage(request.SummaryLanguage),
            SummaryOffsetSeconds = offset
        };
        _downloads[id] = entry;
        _ = Task.Run(() => DownloadAsync(entry, new MediaProbe(id, title, null, false)), CancellationToken.None);
        return new DownloadTicket(id, Type, title);
    }

    private async Task SummarizeSavedFileAsync(MediaEntry entry, MediaProbe probe, CancellationTokenSource timeout)
    {
        var source = entry.SavedSubtitlePath!;
        var summary = await SummarizeSubtitlesAsync(entry, probe, source, timeout).ConfigureAwait(false);
        var summaryPath = PlaceSummary(summary, source, entry.SummaryMode);
        var size = new FileInfo(source).Length;
        Update(entry.Id, e => e with
        {
            Status = "completed", Progress = 1, OutputPath = source,
            SizeBytes = size, DownloadedBytes = size,
            SummaryPath = summaryPath, SummaryError = summary.Error, Process = null
        });
    }

    private async Task<SummaryOutcome> SummarizeSubtitlesAsync(
        MediaEntry entry, MediaProbe probe, string? subtitlePath, CancellationTokenSource downloadTimeout)
    {
        if (!_summary.IsAvailable)
        {
            Log(entry, "summary requested but the summarizer is unavailable");
            return new SummaryOutcome(null, "Streszczenie jest niedostępne: brak skryptu streszczającego albo MEDIA_SUMMARY_ENABLED=false.");
        }
        if (subtitlePath is null || !File.Exists(subtitlePath))
        {
            return new SummaryOutcome(null, "Nie ma napisów, z których można zrobić streszczenie.");
        }

        downloadTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(entry.Cancellation.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(_summary.TimeoutSeconds));
        var output = Path.Combine(entry.TempDirectory!, "summary.txt");
        var (clipStart, _) = ClipRange(entry.Clip);
        var arguments = new List<string>
        {
            "--input", subtitlePath,
            "--output", output,
            "--language", entry.SummaryLanguage ?? _summary.Language,
            "--model", _summary.Model,
            "--fallback-models", _summary.FallbackModels,
            "--offset", (entry.SummaryOffsetSeconds ?? clipStart?.TotalSeconds ?? 0).ToString("0.###", CultureInfo.InvariantCulture),
            "--mode", entry.SummaryMode,
            "--title", probe.Title
        };
        if (!string.IsNullOrWhiteSpace(_summary.OpenCodePath))
        {
            arguments.AddRange(["--opencode", _summary.OpenCodePath]);
        }
        if (!string.IsNullOrWhiteSpace(_summary.StateDirectory))
        {
            arguments.AddRange(["--state-dir", _summary.StateDirectory]);
        }
        if (!string.IsNullOrWhiteSpace(_summary.HostSocket))
        {
            arguments.AddRange(["--host-socket", _summary.HostSocket]);
        }
        if (!string.IsNullOrWhiteSpace(_summary.HostQueue))
        {
            arguments.AddRange(["--host-queue", _summary.HostQueue]);
        }
        if (_summary.ChunkCharacters > 0)
        {
            arguments.AddRange(["--chunk-chars", _summary.ChunkCharacters.ToString(CultureInfo.InvariantCulture)]);
        }

        Update(entry.Id, e => e with { Status = "summarizing", Progress = 0.96 });
        Log(entry, $"summarizing model={_summary.Model} language={entry.SummaryLanguage ?? _summary.Language} mode={entry.SummaryMode}");
        var stopwatch = Stopwatch.StartNew();
        int exitCode;
        string error;
        try
        {
            var process = StartProcess(_summary.Path, arguments, entry.TempDirectory!);
            entry.Process = process;
            using (timeout.Token.Register(() => TryKill(process)))
            {
                var stdoutTask = ReadSummaryProgressAsync(process.StandardOutput, entry);
                var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
                try
                {
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                }
                finally
                {
                    TryKill(process);
                }
                await stdoutTask.ConfigureAwait(false);
                error = await stderrTask.ConfigureAwait(false);
                exitCode = process.ExitCode;
            }
            entry.Process = null;
            process.Dispose();
        }
        catch (OperationCanceledException) when (!entry.Cancellation.IsCancellationRequested)
        {
            _lastSummaryResult = "Przekroczono limit czasu";
            entry.Process = null;
            downloadTimeout.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
            Log(entry, $"summary timed out after {_summary.TimeoutSeconds}s");
            return new SummaryOutcome(null, $"Streszczenie przekroczyło limit {_summary.TimeoutSeconds} s.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _lastSummaryResult = "Nie udało się uruchomić streszczenia";
            entry.Process = null;
            downloadTimeout.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
            Log(entry, $"summary failed to start: {exception.Message}");
            return new SummaryOutcome(null, $"Nie udało się uruchomić streszczenia: {exception.Message}");
        }

        entry.Cancellation.Token.ThrowIfCancellationRequested();
        downloadTimeout.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
        var reason = Tail(StripPythonWarnings(error));
        Log(entry, $"summary exit={exitCode} took={stopwatch.Elapsed.TotalSeconds:0.#}s{(exitCode == 0 ? string.Empty : $": {reason}")}");
        var outcome = exitCode switch
        {
            0 when File.Exists(output) => new SummaryOutcome(output, null),
            SummarizerEmptyExitCode => new SummaryOutcome(null, "Napisy nie zawierają tekstu, więc nie ma czego streszczać."),
            SummarizerRefusedExitCode => new SummaryOutcome(null, $"Model streszczenia odmówił ({reason}). " +
                (reason.Contains("Free usage limit reached", StringComparison.OrdinalIgnoreCase)
                    ? "Wyczerpano limit dostawcy darmowych modeli. Spróbuj ponownie po wskazanym czasie lub podłącz innego dostawcę w OpenCode."
                    : "Sprawdź MEDIA_SUMMARY_MODEL albo podłącz dostawcę w OpenCode.")),
            _ => new SummaryOutcome(null, $"Streszczenie nie powiodło się: {reason}")
        };
        _lastSummaryResult = outcome.Error is null ? "OK" : "Ostatnie wywołanie nie powiodło się";
        return outcome;
    }

    private async Task ReadSummaryProgressAsync(StreamReader reader, MediaEntry entry)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (line.StartsWith("progress ", StringComparison.Ordinal)
                && double.TryParse(line[9..], NumberStyles.Float, CultureInfo.InvariantCulture, out var progress))
                Update(entry.Id, e => e with { Progress = 0.96 + 0.03 * Math.Clamp(progress, 0, 1) });
            else if (line.StartsWith("model-", StringComparison.Ordinal))
                Log(entry, line);
        }
    }

    /// <summary>The subtitle track a summary is made from: the clip-aligned one, else English, else the first.</summary>
    private static string? SummarySource(string directory, string? clipSubtitle)
    {
        if (clipSubtitle is not null)
        {
            return clipSubtitle;
        }
        var files = Directory.EnumerateFiles(directory, "*.srt", SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return files.FirstOrDefault(path => path.EndsWith(".en.srt", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".en-orig.srt", StringComparison.OrdinalIgnoreCase)) ?? files.FirstOrDefault();
    }

    /// <summary>Moves a finished summary next to the delivered file, as "&lt;name&gt;.summary.txt".</summary>
    private static string? PlaceSummary(SummaryOutcome? summary, string deliveredPath, string mode = "normal")
    {
        if (summary?.Path is null)
        {
            return null;
        }
        var directory = Path.GetDirectoryName(deliveredPath)!;
        var stem = Path.GetFileNameWithoutExtension(deliveredPath);
        var suffix = mode == "smart" ? "smart.summary" : "summary";
        for (var index = 1; ; index++)
        {
            var destination = Path.Combine(directory, index == 1
                ? $"{stem}.{suffix}.txt" : $"{stem}.{suffix} ({index}).txt");
            try
            {
                File.Move(summary.Path, destination);
                return destination;
            }
            catch (IOException) when (File.Exists(destination)) { }
        }
    }

    internal async Task<HealthContribution> CheckSummaryHealthAsync(CancellationToken ct)
    {
        if (!_summary.IsAvailable)
            return new("degraded", "Streszczenia wyłączone lub brak skryptu.");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var useHost = !string.IsNullOrWhiteSpace(_summary.HostSocket) || !string.IsNullOrWhiteSpace(_summary.HostQueue);
            using var process = useHost
                ? StartProcess(_summary.Path, ["--check-host"], Path.GetTempPath())
                : StartProcess(_summary.OpenCodePath ?? "opencode", ["--version"], Path.GetTempPath());
            using var cancellation = timeout.Token.Register(() => TryKill(process));
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var version = (await output.ConfigureAwait(false)).Trim();
            await error.ConfigureAwait(false);
            if (process.ExitCode == 0 && version.Length > 0)
                return new("healthy", $"{version}, model: {_summary.Model}, alternatywy: {(_summary.FallbackModels.Length == 0 ? "wyłączone" : _summary.FallbackModels)}, ostatni wynik: {_lastSummaryResult ?? "nie sprawdzano"}");
        }
        catch when (!ct.IsCancellationRequested) { }
        return new("degraded", string.IsNullOrWhiteSpace(_summary.HostSocket) && string.IsNullOrWhiteSpace(_summary.HostQueue)
            ? "OpenCode niedostępny." : "Lokalna usługa OpenCode na hoście niedostępna.");
    }

    private sealed record SummarySettings(
        string Path,
        bool Enabled,
        int TimeoutSeconds,
        string Model,
        string FallbackModels,
        string Language,
        string? OpenCodePath,
        string? StateDirectory,
        string? HostSocket,
        string? HostQueue,
        int ChunkCharacters)
    {
        public bool IsAvailable => Enabled && File.Exists(Path);

        public static SummarySettings FromEnvironment(string? path) => new(
            path ?? Environment.GetEnvironmentVariable("MEDIA_SUMMARIZER_PATH") ?? "/usr/local/bin/homelynx-summarize",
            ReadBooleanSetting(null, "MEDIA_SUMMARY_ENABLED", true),
            ReadPositiveSetting(null, "MEDIA_SUMMARY_TIMEOUT_SECONDS", 1_800),
            Text("MEDIA_SUMMARY_MODEL") ?? "opencode/deepseek-v4.1-flash-free",
            Environment.GetEnvironmentVariable("MEDIA_SUMMARY_FALLBACK_MODELS")
                ?? "opencode/mimo-v2.6-flash-free,opencode/hy4-flash-free,opencode/flint-v1.1-free",
            Text("MEDIA_SUMMARY_LANGUAGE") ?? "pl",
            Text("MEDIA_SUMMARY_OPENCODE_PATH"),
            Text("MEDIA_SUMMARY_STATE_DIR"),
            Text("MEDIA_SUMMARY_HOST_SOCKET"),
            Text("MEDIA_SUMMARY_HOST_QUEUE"),
            int.TryParse(Environment.GetEnvironmentVariable("MEDIA_SUMMARY_CHUNK_CHARS"), out var chunk) && chunk > 0 ? chunk : 0);

        private static string? Text(string variable) =>
            Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value ? value.Trim() : null;
    }
}
