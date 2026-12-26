using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Sofia.Server.Data;
using Sofia.Server.Domain;
using Sofia.Server.Infrastructure;

namespace Sofia.Server.Tools;

/// <summary>
/// Persisted metadata for items shown through <c>show_user</c>. One JSON file per item under
/// <see cref="SofiaOptions.ShowDir"/>, so the popup and its content URLs survive server restarts without a DB table.
/// </summary>
public sealed partial class ShowStore(SofiaOptions options)
{
    public string Dir => options.ShowDir;

    public static bool IsValidId(string? id) => !string.IsNullOrEmpty(id) && IdPattern().IsMatch(id);

    public void Save(ShowItem item)
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(MetadataPath(item.Id), JsonSerializer.Serialize(item, JsonStore.Options));
    }

    public ShowItem? Find(string id)
    {
        if (!IsValidId(id)) return null;
        var path = MetadataPath(id);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<ShowItem>(File.ReadAllText(path), JsonStore.Options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public string InlinePath(string id) => Path.Combine(Dir, id + ".html");

    private string MetadataPath(string id) => Path.Combine(Dir, id + ".json");

    [GeneratedRegex("^show_[a-z0-9]+$")]
    private static partial Regex IdPattern();
}

/// <summary>
/// Presents images, videos, audio, HTML pages and web pages to the user in the chat's Lightroom-style popup. The
/// tool never returns the content to the model: it records <see cref="ShowItem"/>s on the tool call (which the UI
/// uses for the popup and the reopen buttons) and answers with a short confirmation.
/// </summary>
public sealed class ShowUserTool(ShowStore store) : ITool
{
    private const int MaxItems = 12;

    private static readonly Dictionary<string, (string Kind, string Mime)> KindsByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = ("image", "image/png"),
        [".jpg"] = ("image", "image/jpeg"),
        [".jpeg"] = ("image", "image/jpeg"),
        [".gif"] = ("image", "image/gif"),
        [".webp"] = ("image", "image/webp"),
        [".bmp"] = ("image", "image/bmp"),
        [".svg"] = ("image", "image/svg+xml"),
        [".avif"] = ("image", "image/avif"),
        [".ico"] = ("image", "image/x-icon"),
        [".mp4"] = ("video", "video/mp4"),
        [".m4v"] = ("video", "video/mp4"),
        [".webm"] = ("video", "video/webm"),
        [".ogv"] = ("video", "video/ogg"),
        [".mov"] = ("video", "video/quicktime"),
        [".mkv"] = ("video", "video/x-matroska"),
        [".avi"] = ("video", "video/x-msvideo"),
        [".mp3"] = ("audio", "audio/mpeg"),
        [".wav"] = ("audio", "audio/wav"),
        [".ogg"] = ("audio", "audio/ogg"),
        [".oga"] = ("audio", "audio/ogg"),
        [".flac"] = ("audio", "audio/flac"),
        [".m4a"] = ("audio", "audio/mp4"),
        [".aac"] = ("audio", "audio/aac"),
        [".opus"] = ("audio", "audio/ogg"),
        [".html"] = ("html", "text/html; charset=utf-8"),
        [".htm"] = ("html", "text/html; charset=utf-8"),
        [".txt"] = ("text", "text/plain; charset=utf-8"),
        [".md"] = ("markdown", "text/markdown; charset=utf-8"),
        [".markdown"] = ("markdown", "text/markdown; charset=utf-8"),
    };

    public string Name => "show_user";
    public string Description =>
        "Show the user an image, video, audio clip, HTML page, text/Markdown document or web page in a Lightroom-style " +
        "popup inside their chat window. The popup opens immediately and leaves a button in the chat history that " +
        "reopens it after the user closes it. Use it to present files you created or found (PNG/JPG/GIF/WebP/SVG/BMP/AVIF " +
        "images, MP4/WebM/OGV/MOV/MKV/AVI videos, MP3/WAV/OGG/FLAC/M4A/AAC audio, local .html pages, .txt plain-text files " +
        "and .md/.markdown documents with a rendered/source toggle), inline `html`, or an http(s) `url`. Provide a single " +
        "`path`, `url` or `html`, or an `items` array (up to 12) for a gallery with a filmstrip. The tool does not return " +
        "the content to you, so keep your reply short after presenting it.";
    public ToolKind Kind => ToolKind.Interactive;

    public JsonObject Parameters => Schema.Object(
        ("path", Schema.String("Local file to show: image, video, audio, HTML, text (.txt) or Markdown (.md/.markdown). Relative paths resolve against the working directory; absolute paths and ~ are accepted."), false),
        ("url", Schema.String("Absolute http(s) URL to show in the popup."), false),
        ("html", Schema.String("Inline HTML document to show in a sandboxed frame (standalone page)."), false),
        ("title", Schema.String("Optional popup title; defaults to the file name or host."), false),
        ("caption", Schema.String("Optional short caption shown under the title."), false),
        ("items", Schema.Array("Several things to show in one gallery; each item accepts path, url, html, title and caption.", Schema.Object(
            ("path", Schema.String("Local file (image, video, audio, HTML, .txt or .md)."), false),
            ("url", Schema.String("Absolute http(s) URL."), false),
            ("html", Schema.String("Inline HTML document."), false),
            ("title", Schema.String("Optional title."), false),
            ("caption", Schema.String("Optional caption."), false))), false));

    public string Summarize(JsonObject args)
    {
        var entries = Entries(args);
        foreach (var entry in entries)
        {
            var title = Clean(Args.Optional(entry, "title"));
            if (!string.IsNullOrEmpty(title)) return Text.FirstLine(title, 120);
        }
        if (entries.Count > 0)
        {
            var first = entries[0];
            var label = Clean(Args.Optional(first, "path", "file_path", "filePath"))
                        ?? Clean(Args.Optional(first, "url"))
                        ?? (Args.Raw(first, "html") is not null ? "HTML preview" : null);
            if (!string.IsNullOrWhiteSpace(label)) return Text.FirstLine(label, 120);
        }
        return "presentation";
    }

    public Task<ToolResult> ExecuteAsync(ToolContext ctx, JsonObject args, CancellationToken ct)
    {
        var entries = Entries(args);
        if (entries.Count == 0)
            return Task.FromResult(ToolResult.Fail("Provide one of `path`, `url` or `html` (or an `items` array with them)."));
        if (entries.Count > MaxItems)
            return Task.FromResult(ToolResult.Fail($"show_user accepts at most {MaxItems} items per call; got {entries.Count}."));

        var planned = new List<Planned>(entries.Count);
        foreach (var entry in entries)
        {
            var error = Plan(ctx, entry, planned);
            if (error is not null) return Task.FromResult(ToolResult.Fail(error));
        }

        var shown = new List<ShowItem>(planned.Count);
        foreach (var p in planned)
        {
            if (p.InlineHtml is not null)
            {
                Directory.CreateDirectory(store.Dir);
                File.WriteAllText(p.Item.SourcePath!, p.InlineHtml, new UTF8Encoding(false));
            }
            store.Save(p.Item);
            shown.Add(p.Item);
        }
        ctx.Call.Shown = shown;

        var lines = shown.Select(s =>
            $"- {s.Kind}: {s.Title}{(string.IsNullOrWhiteSpace(s.Caption) ? "" : $" — {s.Caption}")}" +
            (s.Kind == "url" ? $" ({s.Url})" : ""));
        var output =
            $"Presented {shown.Count} item{(shown.Count == 1 ? "" : "s")} to the user in the popup:\n" +
            string.Join("\n", lines) +
            "\nThe popup is open in the chat and a reopen button stays in the history. This tool does not return the " +
            "content to you; keep your reply brief.";
        return Task.FromResult(ToolResult.Ok(output));
    }

    private static List<JsonObject> Entries(JsonObject args)
    {
        var entries = new List<JsonObject>();
        if (args["items"] is JsonArray array)
        {
            foreach (var node in array)
                if (node is JsonObject obj) entries.Add(obj);
            if (entries.Count == 0 && array.Count > 0)
                entries.Add(new JsonObject());   // triggers the "needs one of path/url/html" error below
        }
        if (HasSource(args)) entries.Insert(0, args);
        return entries;
    }

    private static bool HasSource(JsonObject args) =>
        !string.IsNullOrWhiteSpace(Args.Optional(args, "path", "file_path", "filePath"))
        || !string.IsNullOrWhiteSpace(Args.Optional(args, "url"))
        || Args.Raw(args, "html") is { Length: > 0 };

    private string? Plan(ToolContext ctx, JsonObject entry, List<Planned> into)
    {
        var pathArg = Clean(Args.Optional(entry, "path", "file_path", "filePath"));
        var urlArg = Clean(Args.Optional(entry, "url"));
        var html = Args.Raw(entry, "html");
        var sources = (pathArg is not null ? 1 : 0) + (urlArg is not null ? 1 : 0) + (html is not null ? 1 : 0);
        if (sources == 0) return "Each shown item needs one of `path`, `url` or `html` (a directory is not a file).";
        if (sources > 1) return "Give each shown item only one of `path`, `url` or `html`.";

        var id = Ids.New("show");
        var title = Clean(Args.Optional(entry, "title"));
        var caption = Clean(Args.Optional(entry, "caption"));

        if (urlArg is not null)
        {
            if (!Uri.TryCreate(urlArg, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                return $"`url` must be an absolute http(s) URL; got \"{urlArg}\".";
            var item = new ShowItem
            {
                Id = id,
                Kind = "url",
                Title = title ?? DefaultUrlTitle(uri),
                Caption = caption,
                Name = uri.Host,
                Mime = "text/html",
                Url = uri.AbsoluteUri,
                ExternalUrl = uri.AbsoluteUri,
            };
            into.Add(new Planned(item, null));
            return null;
        }

        if (html is not null)
        {
            if (string.IsNullOrWhiteSpace(html)) return "`html` is empty; pass the HTML document to show.";
            var item = new ShowItem
            {
                Id = id,
                Kind = "html",
                Title = title ?? "HTML preview",
                Caption = caption,
                Name = "presentation.html",
                Mime = "text/html; charset=utf-8",
                Bytes = Encoding.UTF8.GetByteCount(html),
                Size = Text.HumanSize(Encoding.UTF8.GetByteCount(html)),
                SourcePath = store.InlinePath(id),
                RootDir = store.Dir,
                Url = $"/api/show/{id}/asset/{id}.html",
            };
            into.Add(new Planned(item, html));
            return null;
        }

        string full;
        try
        {
            full = PathUtil.Resolve(ctx.Cwd, pathArg!);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return $"Invalid path \"{pathArg}\": {ex.Message}";
        }
        if (Directory.Exists(full)) return $"\"{full}\" is a directory; pass a file path instead.";
        if (!File.Exists(full)) return $"File not found: {full}";

        var ext = Path.GetExtension(full);
        if (!KindsByExtension.TryGetValue(ext, out var media))
            return $"Unsupported file type \"{(ext.Length > 0 ? ext : "(none)")}\" for {full}. Use an image, video, audio, " +
                   "HTML file, or pass `url` or `html`.";
        var info = new FileInfo(full);
        if (media.Kind == "html")
        {
            var workspaceRoot = ctx.Workspace?.Root;
            var root = !string.IsNullOrWhiteSpace(workspaceRoot) && PathUtil.IsInside(workspaceRoot, full)
                ? PathUtil.Normalize(workspaceRoot)
                : Path.GetDirectoryName(full)!;
            var relative = PathUtil.Relative(root, full).Replace('\\', '/');
            var urlPath = string.Join("/", relative.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
            var item = new ShowItem
            {
                Id = id,
                Kind = "html",
                Title = title ?? info.Name,
                Caption = caption,
                Name = info.Name,
                Mime = media.Mime,
                Bytes = info.Length,
                Size = Text.HumanSize(info.Length),
                SourcePath = full,
                RootDir = root,
                Url = $"/api/show/{id}/asset/{urlPath}",
            };
            into.Add(new Planned(item, null));
            return null;
        }

        var local = new ShowItem
        {
            Id = id,
            Kind = media.Kind,
            Title = title ?? info.Name,
            Caption = caption,
            Name = info.Name,
            Mime = media.Mime,
            Bytes = info.Length,
            Size = Text.HumanSize(info.Length),
            SourcePath = full,
            Url = $"/api/show/{id}/content",
        };
        into.Add(new Planned(local, null));
        return null;
    }

    private static string DefaultUrlTitle(Uri uri) =>
        uri.Host + (uri.AbsolutePath is "" or "/" ? "" : uri.AbsolutePath);

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private sealed record Planned(ShowItem Item, string? InlineHtml);
}
