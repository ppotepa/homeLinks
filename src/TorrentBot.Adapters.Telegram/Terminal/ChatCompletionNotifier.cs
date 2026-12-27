using TorrentBot.Adapters.Telegram.Sdk;
using TorrentBot.Engine.Jobs;
using TorrentBot.Engine.Notifications;

namespace TorrentBot.Adapters.Telegram.Terminal;

/// <summary>Reports a finished download in the chat that started it.</summary>
public sealed class ChatCompletionNotifier(ITelegramMessenger? telegram, TerminalMessenger? terminal) : IDownloadCompletionNotifier
{
    private readonly TelegramDownloadCompletionNotifier? _telegram = telegram is null ? null : new(telegram);
    private readonly TerminalNotifications? _terminal = terminal is null ? null : new(terminal);

    public void Notify(DownloadCompletedEvent completedEvent)
    {
        if (completedEvent.ChatId == TerminalMessenger.ChatId.ToString()) _terminal?.Notify(completedEvent);
        else _telegram?.Notify(completedEvent);
    }
}
