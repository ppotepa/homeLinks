using TorrentBot.Contracts.Capabilities;
using TorrentBot.Contracts.Context;
using TorrentBot.Contracts.Health;

namespace TorrentBot.Plugins.System.Capabilities;

public sealed class HealthCapabilityHandler : ICapabilityHandler
{
    public async Task<CapabilityResult> ExecuteAsync(
        CapabilityContext context,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        var data = new Dictionary<string, object?>
        {
            ["status"] = "healthy",
            ["engine"] = "running",
            ["dryRun"] = context.IsDryRun,
            ["traceId"] = context.Request.TraceId,
            ["timestampUtc"] = DateTimeOffset.UtcNow
        };
        var contributors = context.Engine.GetService<IReadOnlyList<IHealthContributor>>() ?? [];
        var messages = new List<string>();
        foreach (var contributor in contributors)
        {
            var contribution = await contributor.CheckAsync(cancellationToken);
            data[contributor.Name] = new Dictionary<string, object?> { ["status"] = contribution.Status, ["detail"] = contribution.Detail };
            if (contribution.Status != "healthy") data["status"] = "degraded";
            messages.Add($"{contributor.Name}: {contribution.Status} — {contribution.Detail}");
        }
        var message = data["status"]?.ToString() == "healthy" ? "Engine is healthy" : "Engine is degraded";
        if (messages.Count > 0) message += "\n" + string.Join('\n', messages);

        return new CapabilityResult(
            Success: true,
            Data: data,
            Message: message,
            IsDryRun: context.IsDryRun);
    }
}
