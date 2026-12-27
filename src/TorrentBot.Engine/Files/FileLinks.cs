using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace TorrentBot.Engine.Files;

public sealed record FileLink(string Path, bool IsUpload);

/// <summary>
/// Hard-to-guess web addresses for files the bot delivers, so that a text-only chat can hand them over.
/// A link opens one file or folder, never the rest of the library, and expires.
/// </summary>
public sealed class FileLinks
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);
    private static readonly TimeSpan UploadLifetime = TimeSpan.FromHours(2);
    private readonly string _connection;
    private readonly IReadOnlyList<string> _roots;

    public FileLinks(string databasePath, IReadOnlyList<string> baseUrls, IReadOnlyList<string> roots)
    {
        if (baseUrls.Count == 0) throw new ArgumentException("At least one address is required.", nameof(baseUrls));
        BaseUrls = baseUrls.Select(url => url.TrimEnd('/')).ToArray();
        _roots = roots.Select(Path.GetFullPath).ToArray();
        if (Path.GetDirectoryName(Path.GetFullPath(databasePath)) is { } directory) Directory.CreateDirectory(directory);
        _connection = new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString();
        Execute("CREATE TABLE IF NOT EXISTS file_links(token TEXT PRIMARY KEY,path TEXT NOT NULL,upload INTEGER NOT NULL,expires INTEGER NOT NULL)");
    }

    /// <summary>Every address of the file server; the first one is used in generated links.</summary>
    public IReadOnlyList<string> BaseUrls { get; }

    /// <summary>Returns null when HOMELYNX_FILES_URLS is empty, which leaves file links off.</summary>
    public static FileLinks? FromEnvironment()
    {
        var urls = (Environment.GetEnvironmentVariable("HOMELYNX_FILES_URLS") ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (urls.Length == 0) return null;
        string Read(string name, string fallback) =>
            Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : fallback;
        var chat = Read("TORRENTBOT_CHAT_FILES", "./data/chat");
        return new FileLinks(
            Path.Combine(chat, "links.db"),
            urls,
            [Read("TORRENTBOT_MEDIA_ROOT", "/media"), Read("DOWNLOAD_PATH", "/downloads"), Path.Combine(chat, "outbox")]);
    }

    /// <summary>Returns an address for a file or folder inside the shared roots.</summary>
    public string Create(string path)
    {
        var full = Path.GetFullPath(path);
        if (!_roots.Any(root => IsInside(root, full))) throw new InvalidOperationException("Ten plik jest poza biblioteką.");
        var isFolder = Directory.Exists(full);
        if (!isFolder && !File.Exists(full)) throw new FileNotFoundException("Nie ma takiego pliku.", full);

        var token = FindReusable(full) ?? Insert(full, upload: false, Lifetime);
        return $"{BaseUrls[0]}/f/{token}/{(isFolder ? string.Empty : ReadableName(full))}";
    }

    /// <summary>Returns the address of a page that stores uploads in the folder.</summary>
    public string CreateUpload(string folder) => $"{BaseUrls[0]}/u/{Insert(Path.GetFullPath(folder), upload: true, UploadLifetime)}";

    public FileLink? Resolve(string token)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT path,upload FROM file_links WHERE token=$token AND expires>$now";
        command.Parameters.AddWithValue("$token", token);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        using var reader = command.ExecuteReader();
        return reader.Read() ? new FileLink(reader.GetString(0), reader.GetInt64(1) == 1) : null;
    }

    /// <summary>Resolves a path inside a shared folder, or null when it leads elsewhere, also through a symlink.</summary>
    public static string? ResolveInside(string folder, string relative)
    {
        var root = Path.GetFullPath(folder);
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (full == root) return full;
        if (!IsInside(root, full)) return null;
        for (var current = full; current.Length > root.Length; current = Path.GetDirectoryName(current)!)
        {
            if (!Path.Exists(current) || (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return null;
        }
        return full;
    }

    private static bool IsInside(string root, string path) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private string? FindReusable(string path)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT token FROM file_links WHERE path=$path AND upload=0 AND expires>$soon ORDER BY expires DESC LIMIT 1";
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$soon", DateTimeOffset.UtcNow.AddDays(6).ToUnixTimeSeconds());
        return command.ExecuteScalar() as string;
    }

    private string Insert(string path, bool upload, TimeSpan lifetime)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;
        Execute("DELETE FROM file_links WHERE expires<=$now;INSERT INTO file_links(token,path,upload,expires) VALUES($token,$path,$upload,$expires)",
            ("$now", now.ToUnixTimeSeconds()), ("$token", token), ("$path", path), ("$upload", upload ? 1 : 0),
            ("$expires", now.Add(lifetime).ToUnixTimeSeconds()));
        return token;
    }

    /// <summary>A short ASCII name that survives being copied from a terminal; the token alone selects the file.</summary>
    private static string ReadableName(string path)
    {
        var extension = Path.GetExtension(path);
        var name = new StringBuilder();
        foreach (var character in Path.GetFileNameWithoutExtension(path).Replace('ł', 'l').Replace('Ł', 'L').Normalize(NormalizationForm.FormD))
        {
            if (char.IsAsciiLetterOrDigit(character)) name.Append(character);
            else if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark && name.Length > 0 && name[^1] != '-') name.Append('-');
            if (name.Length == 40) break;
        }
        var stem = name.ToString().Trim('-');
        return (stem.Length == 0 ? "plik" : stem) + new string(extension.Where(c => c == '.' || char.IsAsciiLetterOrDigit(c)).ToArray());
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connection);
        connection.Open();
        return connection;
    }

    private void Execute(string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }
}
