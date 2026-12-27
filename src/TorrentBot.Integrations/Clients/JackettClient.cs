using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TorrentBot.Integrations.Interfaces;
using TorrentBot.Integrations.Models;

namespace TorrentBot.Integrations.Clients;

public sealed class JackettClient : IJackettClient
{
    private readonly HttpClient _httpClient;
    private readonly string _baseUrl;
    private readonly string? _apiKey;
    private readonly string[] _indexers;
    private readonly TimeSpan _perIndexerTimeout;
    private readonly ILogger<JackettClient> _logger;

    public JackettClient(
        HttpClient httpClient,
        string baseUrl,
        string? apiKey = null,
        string? indexers = null,
        ILogger<JackettClient>? logger = null,
        TimeSpan? perIndexerTimeout = null)
    {
        _httpClient = httpClient;
        _baseUrl = baseUrl.TrimEnd('/');
        _apiKey = apiKey;
        _indexers = (indexers ?? "all")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _logger = logger ?? NullLogger<JackettClient>.Instance;
        _perIndexerTimeout = perIndexerTimeout ?? TimeSpan.FromSeconds(20);
    }

    public async Task<IReadOnlyList<TorrentSearchResult>> SearchAsync(string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var bag = new ConcurrentBag<TorrentSearchResult>();
        var tasks = _indexers.Select(indexer => SearchIndexerAsync(indexer, query, bag, ct)).ToArray();
        var errors = await Task.WhenAll(tasks).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (errors.Length > 0 && errors.All(error => error is not null))
        {
            // Without this a broken setup looks the same as a search with no matches.
            throw new InvalidOperationException(
                $"Wyszukiwanie nie działa: żaden indekser Jacketta nie odpowiedział ({string.Join("; ", errors.Distinct())}).");
        }
        return DeduplicateResults(bag);
    }

    /// <summary>Adds the indexer's results to the bag and returns why it failed, or null.</summary>
    private async Task<string?> SearchIndexerAsync(
        string indexer,
        string query,
        ConcurrentBag<TorrentSearchResult> bag,
        CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_perIndexerTimeout);

            var encodedQuery = Uri.EscapeDataString(query);
            var url = string.IsNullOrWhiteSpace(_apiKey)
                ? $"{_baseUrl}/api/v2.0/indexers/{indexer}/results?Query={encodedQuery}"
                : $"{_baseUrl}/api/v2.0/indexers/{indexer}/results?apikey={Uri.EscapeDataString(_apiKey)}&Query={encodedQuery}";

            using var response = await _httpClient.GetAsync(url, timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Jackett search failed for {Indexer} with status {StatusCode}", indexer, response.StatusCode);
                return response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                    ? "zły klucz JACKETT_API_KEY"
                    : $"HTTP {(int)response.StatusCode}";
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token).ConfigureAwait(false);

            if (!document.RootElement.TryGetProperty("Results", out var resultsElement)
                || resultsElement.ValueKind != JsonValueKind.Array)
            {
                return "nieoczekiwana odpowiedź";
            }

            foreach (var item in resultsElement.EnumerateArray())
            {
                bag.Add(new TorrentSearchResult(
                    Title: GetPropertyOrDefault(item, "Title") ?? "unknown",
                    MagnetUri: GetPropertyOrDefault(item, "MagnetUri") ?? string.Empty,
                    DownloadUrl: GetPropertyOrDefault(item, "Link") ?? GetPropertyOrDefault(item, "DownloadUrl"),
                    SizeBytes: GetPropertyOrDefaultLong(item, "Size"),
                    Seeders: GetPropertyOrDefaultInt(item, "Seeders"),
                    Indexer: GetPropertyOrDefault(item, "Tracker") ?? GetPropertyOrDefault(item, "Indexer") ?? indexer,
                    InfoHash: GetPropertyOrDefault(item, "InfoHash")));
            }
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or OperationCanceledException)
        {
            _logger.LogWarning("Jackett search error for indexer {Indexer}: {Error}", indexer, ex.GetType().Name);
            return ex is OperationCanceledException ? "przekroczony czas" : "brak połączenia";
        }
    }

    private static List<TorrentSearchResult> DeduplicateResults(IEnumerable<TorrentSearchResult> results)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deduped = new List<TorrentSearchResult>();

        foreach (var result in results.OrderByDescending(r => r.Seeders))
        {
            var key = !string.IsNullOrWhiteSpace(result.InfoHash)
                ? result.InfoHash
                : result.Title.Trim();
            if (!seen.Add(key))
            {
                continue;
            }

            deduped.Add(result);
        }

        return deduped;
    }

    private static string? GetPropertyOrDefault(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long GetPropertyOrDefaultLong(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt64(out var number)
            ? number
            : 0;

    private static int GetPropertyOrDefaultInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt32(out var number)
            ? number
            : 0;
}