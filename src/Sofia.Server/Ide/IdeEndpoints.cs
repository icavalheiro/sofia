using Sofia.Server.Agent;
using Sofia.Server.Data;
using Sofia.Server.Infrastructure;

namespace Sofia.Server.Ide;

/// <summary>
/// Editor bridge routes. Editors post their state and long-poll for commands; the web client reads the state of its
/// workspace and asks an editor to open a file. See docs/server_api.md, "Editor bridge".
/// </summary>
public static class IdeEndpoints
{
    public static void MapIdeApi(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        // --- the editor side ---------------------------------------------------------------
        api.MapPost("/ide/state", (IdeStateReport body, IdeStateStore store) =>
        {
            if (!store.Enabled) throw new ConflictException("The editor bridge is disabled in Settings.");
            store.Report(body);
            return Results.NoContent();
        });

        api.MapDelete("/ide/state/{editorId}", (string editorId, IdeStateStore store) =>
        {
            store.Forget(editorId);
            return Results.NoContent();
        });

        // Long-poll: one idle request per editor window; answers 204 when nothing arrived in time.
        api.MapGet("/ide/commands", async (string editorId, IdeStateStore store, CancellationToken ct) =>
        {
            if (!store.Enabled) return Results.NoContent();
            var command = await store.WaitForCommandAsync(editorId, ct);
            return command is null ? Results.NoContent() : Results.Ok(command);
        });

        // --- the web client side -----------------------------------------------------------
        api.MapGet("/ide/state", (string? path, IdeStateStore store, SofiaDb db) =>
        {
            if (!store.Enabled) return Results.Ok(new IdeStateView());
            if (!string.IsNullOrWhiteSpace(path))
            {
                var normalized = PathUtil.Normalize(path);
                var known = db.Workspaces.FindAll().Any(w => w.IsFolder && PathUtil.Same(w.Path, normalized));
                if (!known) throw new NotFoundException($"No folder workspace is set to '{path}'.");
            }
            return Results.Ok(store.State(path));
        });

        api.MapPost("/ide/open", (IdeOpenRequest body, IdeStateStore store, SofiaDb db) =>
        {
            if (!store.Enabled) throw new ConflictException("The editor bridge is disabled in Settings.");
            if (string.IsNullOrWhiteSpace(body.Path)) throw new ArgumentException("path is required.");
            var path = PathUtil.Normalize(body.Path);
            // Only files inside a folder workspace can be opened: the bridge must not become a way to touch anything else.
            var workspace = db.Workspaces.FindAll().FirstOrDefault(w => w.IsFolder && PathUtil.IsInside(w.Path, path));
            if (workspace is null) throw new ArgumentException($"'{path}' is outside every folder workspace.");
            if (!string.IsNullOrWhiteSpace(body.WorkspacePath) && !PathUtil.Same(body.WorkspacePath, workspace.Path))
                throw new ArgumentException($"'{body.Path}' does not belong to the workspace of this conversation.");
            var line = body.Line is { } requested ? Math.Max(1, requested) : (int?)null;
            var delivered = store.Open(path, line, body.EditorId, workspace.Path);
            return Results.Ok(new { delivered, editorId = body.EditorId, path = PathUtil.Relative(workspace.Path, path), line });
        });
    }
}
