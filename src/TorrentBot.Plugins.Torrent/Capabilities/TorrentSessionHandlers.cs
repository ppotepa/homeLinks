using TorrentBot.Contracts.Capabilities;
using TorrentBot.Contracts.Context;
using TorrentBot.Integrations.Interfaces;
using TorrentBot.Plugins.Downloads;

namespace TorrentBot.Plugins.Torrent.Capabilities;

public sealed class TorrentMoreResultsHandler : ICapabilityHandler
{
    public Task<CapabilityResult> ExecuteAsync(
        CapabilityContext context,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        var conversation = TorrentSearchContext.Resolve(context);
        if (!TorrentSearchConversationState.TryGet(conversation, out var session))
        {
            return Task.FromResult(new CapabilityResult(Success: false, Message: "Brak aktywnego wyszukiwania. Zacznij od /search."));
        }

        var nextPage = session.Page + 1;
        var page = TorrentSearchConversationState.GetPage(conversation, nextPage);
        if (page.Count == 0)
        {
            return Task.FromResult(new CapabilityResult(Success: false, Message: "Nie ma więcej wyników."));
        }

        TorrentSearchConversationState.SetPage(conversation, nextPage);
        return Task.FromResult(BuildResults(session.Query, session.Results, nextPage, "More torrent results"));
    }

    internal static CapabilityResult BuildResults(
        string query,
        IReadOnlyList<DownloadSearchResult> allResults,
        int pageIndex,
        string message) =>
        new(
            Success: true,
            Data: SearchResultsBuilder.BuildPageData(query, allResults, pageIndex),
            Message: message);
}

public sealed class TorrentSelectResultHandler : ICapabilityHandler
{
    public async Task<CapabilityResult> ExecuteAsync(
        CapabilityContext context,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        var conversation = TorrentSearchContext.Resolve(context);
        if (!TorrentSearchConversationState.TryGet(conversation, out var session))
        {
            return new CapabilityResult(Success: false, Message: "Brak aktywnego wyszukiwania. Zacznij od /search.");
        }

        var index = GetInt(parameters, "index") ?? GetInt(parameters, "number");
        if (index is null)
        {
            return new CapabilityResult(Success: false, Message: "Parameter 'index' is required.");
        }

        if (!TorrentSearchDisplay.TrySelectGlobalIndex(index.Value, session.Page, session.PageSize, session.Results.Count, out var globalIndex))
        {
            return new CapabilityResult(Success: false, Message: $"Nie ma wyniku numer {index}. Użyj numeru z listy.");
        }

        var selected = session.Results[globalIndex];
        var registry = context.Engine.GetService<DownloaderRegistry>();
        if (registry is null)
        {
            return new CapabilityResult(Success: false, Message: "Download registry is not available.");
        }

        if (context.IsDryRun)
        {
            return new CapabilityResult(
                Success: true,
                Data: new Dictionary<string, object?> { ["selected"] = selected, ["dryRun"] = true },
                Message: $"Dry-run: would start download for '{selected.Name}'",
                IsDryRun: true);
        }

        // Started as a job, so its progress, cancellation and completion message work like any other download.
        var started = await new TorrentBot.Plugins.Downloads.Capabilities.DownloadStartHandler().ExecuteAsync(
            context,
            new Dictionary<string, object?>
            {
                ["provider"] = "torrent",
                ["magnet"] = string.IsNullOrWhiteSpace(selected.MagnetUri) ? selected.Url : selected.MagnetUri,
                ["query"] = selected.Name
            },
            cancellationToken).ConfigureAwait(false);
        if (!started.Success || started.Data is not IDictionary<string, object?> job)
        {
            return started;
        }

        return started with
        {
            Data = new Dictionary<string, object?>(job, StringComparer.Ordinal)
            {
                ["artifactKind"] = "download_started",
                ["selected"] = selected
            },
            Message = $"Rozpoczęto pobieranie: {selected.Name}"
        };
    }

    private static int? GetInt(IReadOnlyDictionary<string, object?> parameters, string key) =>
        parameters.TryGetValue(key, out var value) && int.TryParse(value?.ToString(), out var number)
            ? number
            : null;
}

public sealed class TorrentCancelSearchHandler : ICapabilityHandler
{
    public Task<CapabilityResult> ExecuteAsync(
        CapabilityContext context,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        TorrentSearchConversationState.Clear(TorrentSearchContext.Resolve(context));
        return Task.FromResult(new CapabilityResult(Success: true, Message: "Zakończono wyszukiwanie."));
    }
}

public sealed class TorrentDownloadCandidateHandler : ICapabilityHandler
{
    public async Task<CapabilityResult> ExecuteAsync(
        CapabilityContext context,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        var title = GetString(parameters, "title") ?? GetString(parameters, "query") ?? GetString(parameters, "name");
        if (string.IsNullOrWhiteSpace(title))
        {
            return new CapabilityResult(Success: false, Message: "Parameter 'title' is required.");
        }

        var jackett = context.Engine.GetService<IJackettClient>();
        if (jackett is null)
        {
            return new CapabilityResult(Success: false, Message: "Jackett client is not available.");
        }

        var results = await jackett.SearchAsync(title, cancellationToken).ConfigureAwait(false);
        if (results.Count == 0)
        {
            return new CapabilityResult(Success: false, Message: $"Nie znaleziono torrentów: {title}.");
        }

        var ordered = results
            .OrderByDescending(r => r.Seeders)
            .Select((result, index) => new DownloadSearchResult(
                $"candidate-{index}",
                result.Title,
                "torrent",
                result.SizeBytes,
                result.Seeders,
                result.MagnetUri,
                result.DownloadUrl))
            .ToList();

        TorrentSearchConversationState.Save(TorrentSearchContext.Resolve(context), title, ordered);
        var select = new TorrentSelectResultHandler();

        return await select.ExecuteAsync(
            context,
            new Dictionary<string, object?> { ["index"] = 1 },
            cancellationToken).ConfigureAwait(false);
    }

    private static string? GetString(IReadOnlyDictionary<string, object?> parameters, string key) =>
        parameters.TryGetValue(key, out var value) ? value?.ToString() : null;
}