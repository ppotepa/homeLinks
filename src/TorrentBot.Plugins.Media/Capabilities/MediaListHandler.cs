using TorrentBot.Contracts.Capabilities;
using TorrentBot.Contracts.Context;
using TorrentBot.Contracts.Query;
using TorrentBot.Engine.Files;

namespace TorrentBot.Plugins.Media.Capabilities;

public sealed class MediaListHandler : ICapabilityHandler
{
    public async Task<CapabilityResult> ExecuteAsync(
        CapabilityContext context,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        var result = await context.Engine.QueryAsync(
            "media_files",
            new QuerySpec(Source: "media_files", Limit: 50),
            cancellationToken).ConfigureAwait(false);

        return new CapabilityResult(
            Success: true,
            Data: new Dictionary<string, object?>
            {
                ["media"] = result.Items,
                ["count"] = result.Count
            },
            Message: Describe(context, result),
            IsDryRun: context.IsDryRun);
    }

    private static string Describe(CapabilityContext context, QueryResult result)
    {
        var root = Environment.GetEnvironmentVariable("TORRENTBOT_MEDIA_ROOT") ?? "/media";
        var files = result.Items
            .Select(item => item.GetValueOrDefault("path")?.ToString())
            .Where(File.Exists)
            .Select(path => new FileInfo(path!))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ToList();
        return files.Count > 0 && context.Engine.GetService<RecentFiles>() is { } recent
            ? $"Biblioteka, od najnowszych ({files.Count}):\n{recent.Show(context.User.UserId, root, files)}"
            : $"Pliki w bibliotece: {result.Count}";
    }
}