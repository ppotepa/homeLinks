using System.Collections.Concurrent;

namespace TorrentBot.Engine.Files;

/// <summary>Remembers the last numbered file list each user saw, so commands accept its numbers.</summary>
public sealed class RecentFiles
{
    private readonly ConcurrentDictionary<string, IReadOnlyList<string>> _lists = new(StringComparer.Ordinal);

    public void Set(string userId, IEnumerable<string> paths) => _lists[userId] = paths.ToArray();

    public string? Get(string userId, int number) =>
        _lists.TryGetValue(userId, out var paths) && number >= 1 && number <= paths.Count ? paths[number - 1] : null;

    /// <summary>Remembers the files and returns them as numbered lines with paths relative to the root.</summary>
    public string Show(string userId, string root, IEnumerable<FileInfo> files)
    {
        var list = files.ToArray();
        Set(userId, list.Select(file => file.FullName));
        return list.Length == 0
            ? "Brak pasujących plików."
            : string.Join('\n', list.Select((file, index) =>
                $"{index + 1,3}. {FormatSize(file.Length),8}  {Path.GetRelativePath(root, file.FullName)}"))
              + "\n\nLink do pliku: /link NUMER (np. /link 1 3). Numer działa też w /gif, /compress, /thumbnail, /extract_audio, /mediainfo i /summary_srt.";
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        _ => $"{bytes / 1024d:0.0} KB"
    };
}
