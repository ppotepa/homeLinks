namespace TorrentBot.Contracts.Presentation;

public static class ConfirmationFormatting
{
    public static string FormatMessage(string message, string token, RenderChannel channel) =>
        channel == RenderChannel.Cli
            ? $"{message}\nConfirm with: --confirm {token}"
            : message;

    public static IReadOnlyList<RenderedButton>? FormatButtons(string token, RenderChannel channel) =>
        channel == RenderChannel.Telegram
            ?
            [
                new RenderedButton("Potwierdź", $"pending:yes:{token}"),
                new RenderedButton("Anuluj", $"pending:no:{token}")
            ]
            : null;
}