using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using TorrentBot.Engine.Files;

namespace TorrentBot.Adapters.Telegram.Host;

/// <summary>Serves linked files to browsers and accepts uploads from the page created by /upload.</summary>
public static class FileShareServer
{
    private const long MaxUploadBytes = 8L * 1024 * 1024 * 1024;
    private static readonly FileExtensionContentTypeProvider ContentTypes = CreateContentTypes();

    public static WebApplication Create(string bindUrl, FileLinks links, Func<string, Task> onUploaded)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseSetting("urls", bindUrl);
        var app = builder.Build();
        app.Use((context, next) =>
        {
            // Tokens must not leak through the Referer header or a search index.
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["X-Robots-Tag"] = "noindex";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return next();
        });
        app.MapMethods("/f/{token}/{**path}", ["GET", "HEAD"], (string token, string? path, HttpContext context) =>
            Serve(links, token, path ?? string.Empty, context));
        app.MapGet("/u/{token}", (string token) =>
            links.Resolve(token) is { IsUpload: true } ? Html(UploadPage) : Gone());
        app.MapPost("/u/{token}", (string token, string? name, HttpContext context) =>
            ReceiveAsync(links, token, name, context, onUploaded));
        return app;
    }

    private static IResult Serve(FileLinks links, string token, string path, HttpContext context)
    {
        if (links.Resolve(token) is not { IsUpload: false } link) return Gone();
        var target = link.Path;
        if (Directory.Exists(link.Path))
        {
            target = FileLinks.ResolveInside(link.Path, path);
            if (target is null) return Gone();
            if (Directory.Exists(target))
            {
                return context.Request.Path.Value!.EndsWith('/')
                    ? Html(FolderPage(target, isRoot: target == Path.GetFullPath(link.Path)))
                    : Results.Redirect(context.Request.Path.ToUriComponent() + "/");
            }
        }
        if (!File.Exists(target)) return Gone();

        if (!ContentTypes.TryGetContentType(target, out var type)) type = "application/octet-stream";
        // Only harmless types open in the browser; anything that could run script is downloaded.
        var opens = type.StartsWith("video/") || type.StartsWith("audio/") || type is "application/pdf" or "image/png" or "image/jpeg" or "image/gif" or "image/webp"
            || type.StartsWith("text/plain");
        var disposition = new ContentDispositionHeaderValue(opens && !context.Request.Query.ContainsKey("download") ? "inline" : "attachment");
        disposition.SetHttpFileName(Path.GetFileName(target));
        context.Response.Headers.ContentDisposition = disposition.ToString();
        return Results.File(target, type, lastModified: File.GetLastWriteTimeUtc(target), enableRangeProcessing: true);
    }

    private static async Task<IResult> ReceiveAsync(FileLinks links, string token, string? name, HttpContext context, Func<string, Task> onUploaded)
    {
        if (links.Resolve(token) is not { IsUpload: true } link) return Gone();
        var safeName = string.Concat(Path.GetFileName((name ?? string.Empty).Replace('\\', '/')).Where(c => !char.IsControl(c))).Trim().TrimStart('.');
        if (safeName.Length == 0) return Results.BadRequest("Brak nazwy pliku.");
        var extension = Path.GetExtension(safeName);
        var stem = Path.GetFileNameWithoutExtension(safeName);
        while (Encoding.UTF8.GetByteCount(stem + extension) > 200 && stem.Length > 1) stem = stem[..^1];

        Directory.CreateDirectory(link.Path);
        var free = new DriveInfo(link.Path).AvailableFreeSpace - (1L << 30);
        if (context.Request.ContentLength is not { } length) return Results.StatusCode(StatusCodes.Status411LengthRequired);
        if (length > MaxUploadBytes || length > free) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = length;

        var partial = Path.Combine(link.Path, $".{Guid.NewGuid():N}.part");
        try
        {
            await using (var file = new FileStream(partial, FileMode.CreateNew))
                await context.Request.Body.CopyToAsync(file, context.RequestAborted).ConfigureAwait(false);

            var destination = Path.Combine(link.Path, stem + extension);
            for (var copy = 2; File.Exists(destination); copy++) destination = Path.Combine(link.Path, $"{stem} ({copy}){extension}");
            File.Move(partial, destination);
            await onUploaded(destination).ConfigureAwait(false);
            return Results.Ok();
        }
        finally
        {
            File.Delete(partial);
        }
    }

    private static string FolderPage(string folder, bool isRoot)
    {
        var rows = new StringBuilder();
        if (!isRoot) rows.Append("<li><a href=\"../\">..</a></li>");
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos().OrderBy(e => e is FileInfo).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (entry.Name.StartsWith('.')) continue;
            var href = Uri.EscapeDataString(entry.Name) + (entry is DirectoryInfo ? "/" : string.Empty);
            var size = entry is FileInfo file ? $"<small>{RecentFiles.FormatSize(file.Length)}</small> <a href=\"{href}?download\">pobierz</a>" : string.Empty;
            rows.Append($"<li><a href=\"{href}\">{WebUtility.HtmlEncode(entry.Name)}</a> {size}</li>");
        }
        return Page(WebUtility.HtmlEncode(Path.GetFileName(folder)), $"<ul>{rows}</ul>");
    }

    private static IResult Html(string html) => Results.Content(html, "text/html; charset=utf-8");

    private static IResult Gone() =>
        Results.Content(Page("Link nie działa", "<p>Link wygasł albo pliku już nie ma. Nowy zrobisz w czacie przez <code>/link</code> lub <code>/upload</code>.</p>"),
            "text/html; charset=utf-8", statusCode: StatusCodes.Status404NotFound);

    private static FileExtensionContentTypeProvider CreateContentTypes()
    {
        var provider = new FileExtensionContentTypeProvider();
        foreach (var extension in new[] { ".srt", ".txt", ".vtt", ".nfo", ".log", ".md" }) provider.Mappings[extension] = "text/plain; charset=utf-8";
        provider.Mappings[".mkv"] = "video/x-matroska";
        return provider;
    }

    private static string Page(string title, string body) => $$"""
        <!doctype html><html lang="pl"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <title>{{title}}</title><style>
        :root{color-scheme:light dark}body{font:16px/1.5 system-ui,sans-serif;max-width:46rem;margin:2rem auto;padding:0 1rem;overflow-wrap:anywhere}
        h1{font-size:1.3rem}li{margin:.4rem 0}small{opacity:.7}
        #drop{border:2px dashed;border-radius:.5rem;padding:3rem 1rem;text-align:center;cursor:pointer;display:block}#drop.over{background:#8883}
        </style></head><body><h1>{{title}}</h1>{{body}}</body></html>
        """;

    private static readonly string UploadPage = Page("Wyślij pliki do homeLinks", """
        <label id="drop">Przeciągnij pliki tutaj albo kliknij, żeby wybrać<input id="pick" type="file" multiple hidden></label><ul id="list"></ul>
        <script>
        const drop=document.getElementById('drop'),pick=document.getElementById('pick'),list=document.getElementById('list');
        const send=file=>new Promise(done=>{
          const row=list.appendChild(document.createElement('li')),show=text=>row.textContent=file.name+' - '+text;
          const request=new XMLHttpRequest();
          request.open('POST',location.pathname+'?name='+encodeURIComponent(file.name));
          request.upload.onprogress=e=>show(Math.floor(100*e.loaded/e.total)+'%');
          request.onload=()=>{show(request.status===200?'gotowe':request.status===413?'plik jest za duży':request.status===404?'link wygasł, wpisz /upload jeszcze raz':'błąd '+request.status);done()};
          request.onerror=()=>{show('błąd połączenia');done()};
          show('czeka');request.send(file);
        });
        const sendAll=async files=>{for(const file of files)await send(file)};
        pick.onchange=()=>sendAll([...pick.files]);
        drop.ondragover=e=>{e.preventDefault();drop.classList.add('over')};
        drop.ondragleave=()=>drop.classList.remove('over');
        drop.ondrop=e=>{e.preventDefault();drop.classList.remove('over');sendAll([...e.dataTransfer.files])};
        </script>
        """);
}
