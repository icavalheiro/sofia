using Sofia.Server.Infrastructure;

namespace Sofia.Server.Ide;

// Editor bridge protocol v1: an editor (the VS Code companion extension in ide/vscode today, any other editor later)
// posts the state of its open files and selections to POST /api/ide/state, and picks up commands from
// GET /api/ide/commands. Everything here is editor-agnostic on purpose: only `kind` and `editorName` identify a client.

/// <summary>One caret or selection range inside an open file. Lines are 1-based, as editors report them.</summary>
public sealed class IdeSelection
{
    public int StartLine { get; set; }
    public int EndLine { get; set; }
    public int? StartColumn { get; set; }
    public int? EndColumn { get; set; }
    /// <summary>Selected text: full in the store, capped to <see cref="IdeStateStore.PreviewChars"/> in views. Empty for a plain caret.</summary>
    public string? Text { get; set; }
    /// <summary>Full length of <see cref="Text"/> before the preview cap.</summary>
    public int Chars { get; set; }
    public bool Truncated { get; set; }
}

/// <summary>One open file reported by an editor.</summary>
public sealed class IdeFileState
{
    /// <summary>Absolute path.</summary>
    public string Path { get; set; } = "";
    /// <summary>Path relative to the reported workspace folder (computed by the server).</summary>
    public string? RelPath { get; set; }
    public string? LanguageId { get; set; }
    /// <summary>The file the user is looking at (the active editor of that window).</summary>
    public bool Active { get; set; }
    /// <summary>The buffer holds unsaved changes, so line numbers may not match the file on disk.</summary>
    public bool Dirty { get; set; }
    public int? Lines { get; set; }
    /// <summary>Line of the caret without a selection (1-based).</summary>
    public int? CursorLine { get; set; }
    public List<IdeSelection> Selections { get; set; } = [];
}

/// <summary>What a client posts: one editor window and every file it has open.</summary>
public sealed class IdeStateReport
{
    /// <summary>Stable id of the window; the same client keeps using it, and DELETE removes it.</summary>
    public string EditorId { get; set; } = "";
    public string EditorName { get; set; } = "VS Code";
    /// <summary>Client flavour: 'vscode' today. No server logic depends on it.</summary>
    public string Kind { get; set; } = "vscode";
    /// <summary>Folders this window has open (absolutely resolved by the server). Files outside them are dropped.</summary>
    public List<string> WorkspaceFolders { get; set; } = [];
    public string? ActiveFile { get; set; }
    public List<IdeFileState> Files { get; set; } = [];
}

/// <summary>One live editor, as the API and the `ide.updated` event expose it.</summary>
public sealed class IdeEditorView
{
    public string EditorId { get; set; } = "";
    public string EditorName { get; set; } = "";
    public string Kind { get; set; } = "";
    public List<string> WorkspaceFolders { get; set; } = [];
    public string? ActiveFile { get; set; }
    public List<IdeFileState> Files { get; set; } = [];
    /// <summary>When the server last heard from this editor.</summary>
    public DateTime UpdatedAt { get; set; }
}

/// <summary>Every editor reporting right now (optionally only those working under one folder).</summary>
public sealed class IdeStateView
{
    public List<IdeEditorView> Editors { get; set; } = [];
}

/// <summary>`ide.updated` payload: the editor's new view, or a removal when it stopped reporting.</summary>
public sealed class IdeUpdate
{
    public string EditorId { get; set; } = "";
    /// <summary>Null when the editor went away (DELETE, stale or disabled bridge).</summary>
    public IdeEditorView? Editor { get; set; }
}

/// <summary>A command queued for an editor and delivered by its long-poll.</summary>
public sealed class IdeCommand
{
    /// <summary>'open' — focus a file at a line.</summary>
    public string Kind { get; set; } = "open";
    public string Path { get; set; } = "";
    public int? Line { get; set; }
    public string RequestId { get; set; } = Ids.New("idecmd");
}

public sealed class IdeOpenRequest
{
    public string Path { get; set; } = "";
    public int? Line { get; set; }
    /// <summary>Target window; when omitted, every editor working under <see cref="WorkspacePath"/> gets it.</summary>
    public string? EditorId { get; set; }
    /// <summary>Workspace folder used to pick the target editor window and to scope the path.</summary>
    public string? WorkspacePath { get; set; }
}

/// <summary>
/// Settings of the editor bridge, stored as one JSON column on <c>ServerConfig</c>. The switch is checked by every
/// bridge route and by the tools, so turning it off removes the feature without restarting the server.
/// </summary>
public sealed class IdeConfig
{
    public bool Enabled { get; set; } = true;
    /// <summary>Selected text sent to the model per file/selection; longer selections are cut and marked as truncated.</summary>
    public int MaxSelectionChars { get; set; } = 20_000;
}

/// <summary>Rendering of <see cref="Domain.EditorContextRef"/> for the model: shared by the prompt and the `ide_state` tool.</summary>
public static class EditorContextFormat
{
    /// <summary>Renders selections as an <c>&lt;editor_context&gt;</c> block the model can attribute to exact lines.</summary>
    public static string Block(IReadOnlyList<Domain.EditorContextRef> items)
    {
        if (items.Count == 0) return "";
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("<editor_context>");
        sb.AppendLine("Selections from the user's editor. Line numbers are 1-based and refer to the editor buffer, which may hold unsaved changes (marked dirty); re-read the file before editing it.");
        foreach (var item in items)
        {
            var flags = item.Dirty ? ", dirty buffer" : "";
            var cut = item.Truncated ? ", truncated" : "";
            var name = string.IsNullOrEmpty(item.EditorName) ? "" : $" in {item.EditorName}";
            sb.AppendLine();
            sb.AppendLine($"### {item.RelPath} (lines {item.StartLine}-{item.EndLine}{flags}{cut}{name})");
            if (string.IsNullOrEmpty(item.Text))
            {
                sb.AppendLine("(no text: the user's caret is on that line)");
                continue;
            }
            // Four backticks when the selection itself contains a fence, so the block never closes early.
            var fence = item.Text.Contains("```", StringComparison.Ordinal) ? "````" : "```";
            sb.AppendLine(fence + (item.LanguageId ?? ""));
            sb.AppendLine(item.Text.TrimEnd());
            sb.AppendLine(fence);
        }
        sb.AppendLine("</editor_context>");
        return sb.ToString().TrimEnd();
    }

    /// <summary>Short label used by tools and logs: `src/Foo.ts:12-40`.</summary>
    public static string Label(Domain.EditorContextRef item) =>
        item.StartLine == item.EndLine ? $"{item.RelPath}:{item.StartLine}" : $"{item.RelPath}:{item.StartLine}-{item.EndLine}";
}
