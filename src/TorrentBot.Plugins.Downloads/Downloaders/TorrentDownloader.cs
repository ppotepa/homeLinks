using TorrentBot.Integrations.Interfaces;
using TorrentBot.Integrations.Models;

namespace TorrentBot.Plugins.Downloads.Downloaders;

public sealed class TorrentDownloader : IDownloader
{
    private static readonly string[] TerminalStates =
        ["completed", "seeding", "uploading", "stalledup", "missingfiles", "error"];

    private readonly IJackettClient _jackett;
    private readonly IQBittorrentClient _qBittorrent;
    private IReadOnlyList<TorrentSearchResult> _lastSearchResults = [];

    public TorrentDownloader(IJackettClient jackett, IQBittorrentClient qBittorrent)
    {
        _jackett = jackett;
        _qBittorrent = qBittorrent;
    }

    public string Type => "torrent";
    public string DisplayName => "Torrent (Jackett + qBittorrent)";

    public async Task<DownloadSearchResults> SearchAsync(DownloadSearchRequest request, CancellationToken ct = default)
    {
        var results = await _jackett.SearchAsync(request.Query, ct).ConfigureAwait(false);
        _lastSearchResults = results;

        var items = results.Select((result, index) => new DownloadSearchResult(
            Id: $"torrent-{index}",
            Name: result.Title,
            Provider: Type,
            SizeBytes: result.SizeBytes,
            Seeders: result.Seeders,
            MagnetUri: result.MagnetUri,
            Url: result.DownloadUrl)).ToList();

        return new DownloadSearchResults(items);
    }

    public async Task<DownloadTicket> StartAsync(DownloadStartRequest request, CancellationToken ct = default)
    {
        var url = ResolveStartUrl(request);
        var known = (await _qBittorrent.ListTorrentsAsync(ct).ConfigureAwait(false)).Select(t => t.Hash).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hash = await _qBittorrent.AddTorrentAsync(
            new AddTorrentRequest(url, request.SavePath, request.Category),
            ct).ConfigureAwait(false);

        // The torrent appears on the list a moment after it is added.
        var expected = GetInfoHash(url);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var torrents = await _qBittorrent.ListTorrentsAsync(ct).ConfigureAwait(false);
            var added = torrents.FirstOrDefault(t => t.Hash.Equals(expected, StringComparison.OrdinalIgnoreCase)
                || t.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase)
                || (expected is null && !known.Contains(t.Hash)));
            if (added is not null)
            {
                return new DownloadTicket(added.Hash, Type, string.IsNullOrWhiteSpace(added.Name) ? request.Query ?? "torrent" : added.Name);
            }
            await Task.Delay(500, ct).ConfigureAwait(false);
        }

        throw new InvalidOperationException("qBittorrent nie przyjął torrenta: link nie działa albo torrent jest już na liście (/torrents).");
    }

    /// <summary>Reads the hexadecimal hash from a magnet link.</summary>
    private static string? GetInfoHash(string url)
    {
        var match = System.Text.RegularExpressions.Regex.Match(url, "urn:btih:([0-9a-f]{40})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string DescribeState(TorrentInfo torrent)
    {
        if (torrent.Paused) return "paused";
        if (torrent.State is "error" or "missingFiles") return "failed";
        // A finished torrent keeps seeding, so qBittorrent itself never reports "completed".
        return torrent.Progress >= 100 && torrent.State is ("uploading" or "stalledUP" or "queuedUP" or "forcedUP" or "pausedUP" or "stoppedUP")
            ? "completed"
            : torrent.State;
    }

    public async Task<DownloadStatus> GetStatusAsync(string downloadId, CancellationToken ct = default)
    {
        var torrents = await _qBittorrent.ListTorrentsAsync(ct).ConfigureAwait(false);
        var torrent = torrents.FirstOrDefault(t => t.Hash.Equals(downloadId, StringComparison.OrdinalIgnoreCase))
                      ?? throw new KeyNotFoundException($"Torrent '{downloadId}' was not found.");

        // Map rich qBittorrent state into DownloadStatus
        double dls = torrent.DownloadSpeed;
        double ups = torrent.UploadSpeed;
        long? eta = null;
        if (dls > 0 && torrent.SizeBytes > torrent.DownloadedBytes)
        {
            eta = (long)((torrent.SizeBytes - torrent.DownloadedBytes) / dls);
        }

        return new DownloadStatus(
            torrent.Hash,
            Type,
            torrent.Name,
            DescribeState(torrent),
            torrent.Progress,
            torrent.SizeBytes,
            torrent.DownloadedBytes,
            DownloadSpeed: dls,
            UploadSpeed: ups,
            Category: string.IsNullOrWhiteSpace(torrent.Category) ? null : torrent.Category,
            EtaSeconds: eta,
            OutputPath: string.IsNullOrWhiteSpace(torrent.ContentPath) ? null : torrent.ContentPath,
            Error: torrent.State is "error" or "missingFiles" ? $"qBittorrent zgłosił błąd torrenta: {torrent.State}" : null);
    }

    public Task PauseAsync(string downloadId, CancellationToken ct = default) =>
        _qBittorrent.PauseAsync(downloadId, ct);

    public Task ResumeAsync(string downloadId, CancellationToken ct = default) =>
        _qBittorrent.ResumeAsync(downloadId, ct);

    public Task CancelAsync(string downloadId, CancellationToken ct = default) =>
        _qBittorrent.DeleteAsync(downloadId, deleteFiles: false, ct);

    public async Task<int> CancelAllAsync(CancellationToken ct = default)
    {
        var torrents = await _qBittorrent.ListTorrentsAsync(ct).ConfigureAwait(false);
        var active = torrents
            .Where(t => t.Progress < 1.0
                || !TerminalStates.Contains(t.State.Trim().ToLowerInvariant(), StringComparer.Ordinal))
            .ToList();

        foreach (var torrent in active)
            await _qBittorrent.DeleteAsync(torrent.Hash, deleteFiles: false, ct).ConfigureAwait(false);

        return active.Count;
    }

    private string ResolveStartUrl(DownloadStartRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.Magnet))
        {
            return request.Magnet;
        }

        if (!string.IsNullOrWhiteSpace(request.Url))
        {
            return request.Url;
        }

        if (request.SearchIndex is >= 0 && request.SearchIndex.Value < _lastSearchResults.Count)
        {
            var selected = _lastSearchResults[request.SearchIndex.Value];
            return !string.IsNullOrWhiteSpace(selected.MagnetUri)
                ? selected.MagnetUri
                : selected.DownloadUrl ?? throw new InvalidOperationException("Selected torrent has no magnet or URL.");
        }

        throw new InvalidOperationException("Torrent start requires magnet, url, or searchIndex.");
    }
}
