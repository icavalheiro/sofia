using System.Text;
using System.Text.Json.Nodes;
using Sofia.Server.Ide;
using Sofia.Server.Infrastructure;
using Sofia.Server.Tools;

namespace Sofia.Server.Tools;

/// <summary>
/// What the user has open in their editor right now (open files, the active one, selections with the selected code).
/// The editor bridge answers it without touching the disk, so unsaved buffers are included.
/// </summary>
public sealed class IdeStateTool(IdeStateStore store) : ITool
{
    public string Name => "ide_state";
    public string Description =>
        "Show the files the user currently has open in their editor (VS Code editor bridge) for this workspace: the active file, " +
        "every other open file, and the line ranges they selected together with the selected code. Use it when the request says " +
        "\"this file\", \"the function I selected\", \"the code I am looking at\" or otherwise refers to the editor without naming a " +
        "file. The text comes from the editor buffer, which may hold unsaved changes (marked dirty). Nothing is returned when no " +
        "editor is connected or the owner is not using one.";
    public ToolKind Kind => ToolKind.Read;
    public JsonObject Parameters => Schema.Object();

    public string Summarize(JsonObject args) => "editor";

    public Task<ToolResult> ExecuteAsync(ToolContext ctx, JsonObject args, CancellationToken ct)
    {
        if (!ctx.Workspace.IsFolder)
            return Task.FromResult(ToolResult.Fail("The editor bridge only applies to folder workspaces; this conversation is not attached to one."));
        if (!store.Enabled)
            return Task.FromResult(ToolResult.Fail("The editor bridge is disabled in Settings (Editor bridge → Enabled)."));

        var files = store.FilesFor(ctx.Workspace.Path);
        if (files.Count == 0)
            return Task.FromResult(ToolResult.Ok(
                $"No editor is reporting an open file for '{ctx.Workspace.Path}'. The owner may not have the editor bridge running " +
                "(VS Code extension: ide/vscode, setting sofia.enabled), or they may have nothing open in that folder."));

        var sb = new StringBuilder();
        var active = files.FirstOrDefault(f => f.Active);
        sb.AppendLine($"Workspace {ctx.Workspace.Path} · {files.Count} open file(s){(active is null ? "" : $" · active {Rel(ctx, active.Path)}")}");
        foreach (var file in files.OrderByDescending(f => f.Active).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
        {
            var flags = new List<string>
            {
                file.LanguageId ?? "text",
            };
            if (file.Lines is > 0) flags.Add($"{file.Lines} lines");
            if (file.Active) flags.Add("active");
            if (file.Dirty) flags.Add("dirty (unsaved changes)");
            sb.AppendLine();
            sb.AppendLine($"## {Rel(ctx, file.Path)} ({string.Join(", ", flags)})");
            if (file.Selections.Count == 0)
            {
                sb.AppendLine(file.CursorLine is { } caret ? $"caret on line {caret}, no selection" : "no selection");
                continue;
            }
            foreach (var selection in file.Selections)
            {
                var range = selection.StartLine == selection.EndLine ? $"line {selection.StartLine}" : $"lines {selection.StartLine}-{selection.EndLine}";
                var text = selection.Text ?? "";
                sb.AppendLine($"selection {range} ({selection.Chars} chars{(selection.Truncated ? ", truncated here" : "")}):");
                if (text.Length == 0) continue;
                var fence = text.Contains("```", StringComparison.Ordinal) ? "````" : "```";
                sb.AppendLine(fence + (file.LanguageId ?? ""));
                sb.AppendLine(text.TrimEnd());
                sb.AppendLine(fence);
            }
        }
        return Task.FromResult(ToolResult.Ok(sb.ToString().TrimEnd()));
    }

    private static string Rel(ToolContext ctx, string path) => PathUtil.Relative(ctx.Workspace.Path, path);
}

/// <summary>Focuses a file (and line) in the user's editor through the bridge.</summary>
public sealed class IdeOpenTool(IdeStateStore store) : ITool
{
    public string Name => "ide_open";
    public string Description =>
        "Open a file in the user's editor and put the cursor on a line (VS Code editor bridge). Use it after editing or to point " +
        "the user at the exact place you are talking about.";
    public ToolKind Kind => ToolKind.Read;
    public JsonObject Parameters => Schema.Object(
        ("path", Schema.String("File path, relative to the workspace or absolute."), true),
        ("line", Schema.Integer("1-based line to reveal and put the cursor on."), false));

    public string Summarize(JsonObject args) => Args.Optional(args, "path") ?? "file";

    public Task<ToolResult> ExecuteAsync(ToolContext ctx, JsonObject args, CancellationToken ct)
    {
        var raw = Args.Required(args, "path", "file");
        if (!ctx.Workspace.IsFolder) return Task.FromResult(ToolResult.Fail("The editor bridge only applies to folder workspaces."));
        if (!store.Enabled) return Task.FromResult(ToolResult.Fail("The editor bridge is disabled in Settings (Editor bridge → Enabled)."));

        var path = PathUtil.Resolve(ctx.Cwd, raw);
        if (!PathUtil.IsInside(ctx.Workspace.Path, path))
            return Task.FromResult(ToolResult.Fail($"'{raw}' is outside the workspace ({ctx.Workspace.Path})."));
        var line = Args.Int(args, "line");
        var delivered = store.Open(path, line, null, ctx.Workspace.Path);
        var rel = PathUtil.Relative(ctx.Workspace.Path, path);
        return Task.FromResult(delivered > 0
            ? ToolResult.Ok($"Opened {rel}{(line is { } l ? $":{l}" : "")} in the editor.")
            : ToolResult.Fail($"No editor is connected for this workspace, so {rel} could not be opened. The owner may not have the VS Code extension running."));
    }
}
