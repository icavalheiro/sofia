using Microsoft.AspNetCore.StaticFiles;
using Sofia.Server.Agent;
using Sofia.Server.Domain;
using Sofia.Server.Infrastructure;
using Sofia.Server.Tools;

namespace Sofia.Server.Api;

/// <summary>
/// Serves the files presented by the <c>show_user</c> tool. Local media and HTML entries come from
/// <c>/api/show/{id}/content</c>; relative assets referenced by an HTML page are served from
/// <c>/api/show/{id}/asset/{path}</c>, confined to the page's <see cref="ShowItem.RootDir"/>.
/// </summary>
public static class ShowEndpoints
{
    /// <summary>
    /// Applied to HTML and SVG responses: scripts may run for interactivity but never with the harness origin
    /// (no <c>allow-same-origin</c>), so a shown page cannot read the UI, local storage or the loopback API.
    /// </summary>
    public const string SandboxCsp = "sandbox allow-scripts allow-forms allow-modals allow-popups allow-downloads allow-presentation";

    private static readonly FileExtensionContentTypeProvider Types = new();

    public static void MapShowApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/show/{id}/content", (string id, HttpContext http, ShowStore store) =>
        {
            var item = store.Find(id) ?? throw new NotFoundException("Show item not found.");
            if (string.IsNullOrWhiteSpace(item.SourcePath) || !File.Exists(item.SourcePath))
                throw new NotFoundException("The shown file is missing.");
            var download = WantsDownload(http);
            ApplySecurityHeaders(http.Response, item.Mime, item.SourcePath);
            return download
                ? Results.File(item.SourcePath, item.Mime, item.Name, enableRangeProcessing: true)
                : Results.File(item.SourcePath, item.Mime, enableRangeProcessing: true);
        });

        api.MapGet("/show/{id}/asset/{**path}", (string id, string? path, HttpContext http, ShowStore store) =>
        {
            var item = store.Find(id) ?? throw new NotFoundException("Show item not found.");
            var resolved = ResolveAsset(item, path) ?? throw new NotFoundException("Asset not found.");
            var mime = ContentTypeFor(resolved);
            ApplySecurityHeaders(http.Response, mime, resolved);
            return WantsDownload(http)
                ? Results.File(resolved, mime, Path.GetFileName(resolved), enableRangeProcessing: true)
                : Results.File(resolved, mime, enableRangeProcessing: true);
        });
    }

    /// <summary>Resolves an HTML asset path inside the item's root folder; null when missing or outside the root.</summary>
    internal static string? ResolveAsset(ShowItem item, string? relative)
    {
        if (string.IsNullOrWhiteSpace(item.RootDir) || string.IsNullOrWhiteSpace(relative)) return null;
        if (relative.Contains('\0')) return null;
        string root, candidate;
        try
        {
            root = Path.GetFullPath(item.RootDir);
            candidate = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        if (!PathUtil.IsInside(root, candidate)) return null;
        return File.Exists(candidate) ? candidate : null;
    }

    internal static string ContentTypeFor(string path) =>
        Types.TryGetContentType(path, out var type) && !string.IsNullOrWhiteSpace(type) ? type : "application/octet-stream";

    private static bool WantsDownload(HttpContext http) =>
        http.Request.Query["download"].ToString() is "1" or "true";

    private static void ApplySecurityHeaders(HttpResponse response, string mime, string path)
    {
        if (IsSandboxed(mime, path)) response.Headers["Content-Security-Policy"] = SandboxCsp;
        response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    private static bool IsSandboxed(string mime, string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return mime.StartsWith("text/html", StringComparison.OrdinalIgnoreCase)
            || mime is "application/xhtml+xml" or "image/svg+xml"
            || ext is ".html" or ".htm" or ".xhtml" or ".svg";
    }
}
