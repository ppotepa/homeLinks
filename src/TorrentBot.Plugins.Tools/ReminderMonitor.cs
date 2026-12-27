using Microsoft.Data.Sqlite;

namespace TorrentBot.Plugins.Tools;

public sealed record Reminder(long Id, string UserId, string Body, DateTimeOffset Due)
{
    private const string TimerPrefix = "TIMER: ";

    public string Describe() => Body.StartsWith(TimerPrefix, StringComparison.Ordinal)
        ? $"⏰ Minutnik: {Body[TimerPrefix.Length..]}"
        : $"⏰ Przypomnienie: {Body}{(DateTimeOffset.UtcNow - Due > TimeSpan.FromMinutes(5) ? $" (z {Due.ToLocalTime():yyyy-MM-dd HH:mm})" : string.Empty)}";
}

/// <summary>Delivers reminders and timers when they are due.</summary>
public sealed class ReminderMonitor(ToolsStore store)
{
    /// <param name="deliver">Sends the reminder; returns false when its user cannot be reached, which keeps it waiting.</param>
    public async Task RunAsync(Func<Reminder, Task<bool>> deliver, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        var retryAt = new Dictionary<long, DateTimeOffset>();
        try
        {
            do
            {
                foreach (var reminder in await ReadDueAsync().ConfigureAwait(false))
                {
                    var now = DateTimeOffset.UtcNow;
                    if (retryAt.TryGetValue(reminder.Id, out var next) && now < next) continue;
                    retryAt[reminder.Id] = now.AddMinutes(5);
                    try
                    {
                        if (!await deliver(reminder).ConfigureAwait(false)) continue;
                        await store.CompleteReminder(reminder).ConfigureAwait(false);
                        retryAt.Remove(reminder.Id);
                    }
                    catch (Exception exception) when (!ct.IsCancellationRequested)
                    {
                        Console.Error.WriteLine($"[reminders] #{reminder.Id} failed: {exception.GetType().Name}: {exception.Message}");
                    }
                }
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task<IReadOnlyList<Reminder>> ReadDueAsync()
    {
        try
        {
            return await store.DueReminders(DateTimeOffset.UtcNow).ConfigureAwait(false);
        }
        catch (SqliteException exception)
        {
            Console.Error.WriteLine($"[reminders] read failed: {exception.Message}");
            return [];
        }
    }
}
