using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Sofia.Server.Context;
using Sofia.Server.Domain;
using Sofia.Server.Infrastructure;

namespace Sofia.Server.Tools;

/// <summary>
/// Lists native OS windows and captures a chosen one as an image attachment. The capture brings the window to the
/// foreground first (so GPU-composed windows are not black), which steals the user's focus; every capture needs
/// approval for that specific window even in full mode.
/// </summary>
public sealed class ScreenTool(IWindowCapture capture, Func<byte[], string, string, Attachment>? saveImage = null) : ITool
{
    public string Name => "screen";
    public string Description =>
        "List native OS windows and take a screenshot of one. Call `list` first to get window ids, then `capture` with " +
        "that id (and its pid to guard against reused ids). Capturing brings the window to the foreground, stealing " +
        "the user's focus, and requires their approval for that window. Windows only for now: on macOS and Linux " +
        "window capture is not implemented yet. The image is attached to the chat and sent to vision-capable models.";
    public ToolKind Kind => ToolKind.Screen;
    public JsonObject Parameters => Schema.Object(
        ("action", Schema.Enum("What to do. `list` shows visible windows (titles, ids, process, bounds); `capture` screenshots one window. An `id` without an action means capture.", "list", "capture"), false),
        ("id", Schema.String("Window id from `list`, required for `capture`."), false),
        ("pid", Schema.Integer("Process id from `list`; when supplied it must still match the window id, so a reused id cannot capture a different app."), false),
        ("title", Schema.String("Optional title from `list`; shown on the approval card so the user knows which window is being captured."), false));

    public string Summarize(JsonObject args) => ActionOf(args) == "list"
        ? "native windows"
        : $"window {Args.Optional(args, "title", "id") ?? "?"}";

    public Task<ToolResult> ExecuteAsync(ToolContext ctx, JsonObject args, CancellationToken ct)
    {
        var action = ActionOf(args);
        if (!capture.IsSupported)
            return Task.FromResult(ToolResult.Fail("Native window capture is only implemented on Windows right now; use the `browser` tool for web pages."));

        if (action == "list") return Task.FromResult(List());
        var id = Args.Optional(args, "id");
        if (string.IsNullOrWhiteSpace(id)) return Task.FromResult(ToolResult.Fail("Missing required argument 'id'; call `screen` with action 'list' first."));
        if (saveImage is null) return Task.FromResult(ToolResult.Fail("Screenshots are not available in this setup."));

        var pid = Args.Int(args, "pid");
        var windows = capture.List();
        var window = windows.FirstOrDefault(w => w.Id == id && (pid is null || w.Pid == pid.Value));
        if (window is null)
        {
            var sameId = windows.FirstOrDefault(w => w.Id == id);
            return Task.FromResult(sameId is not null
                ? ToolResult.Fail($"Window {id} now belongs to pid {sameId.Pid}, not {pid}; call `screen list` again.")
                : ToolResult.Fail($"Window {id} is not visible any more; call `screen list` again."));
        }

        try
        {
            var bytes = capture.Capture(window);
            var image = saveImage(bytes, "image/png", $"window-{window.Id}-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            var text = $"Window screenshot attached ({image.Size}): \"{window.Title}\" (id {window.Id}, pid {window.Pid}).\n" +
                       $"Path: {image.StoragePath}\n" +
                       "The window was brought to the foreground for the capture, so it now has focus; the user may move or close it while you work.\n" +
                       "If you cannot see the image, describe what you need and ask the user to keep the window open.";
            return Task.FromResult(ToolResult.WithImages(text, [image]));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or PlatformNotSupportedException or System.ComponentModel.Win32Exception)
        {
            return Task.FromResult(ToolResult.Fail($"{ex.GetType().Name}: {ex.Message}"));
        }
    }

    private ToolResult List()
    {
        var windows = capture.List();
        var shown = windows.Take(100);
        var lines = shown.Select(w =>
            $"- id={w.Id} pid={w.Pid} {w.Process}: \"{w.Title}\" {w.Width}x{w.Height} at ({w.X},{w.Y})" +
            $"{(w.Minimized ? " [minimized]" : "")}{(string.IsNullOrWhiteSpace(w.Exe) ? "" : $" exe={w.Exe}")}");
        var note = windows.Count > 100 ? $"\nShowing 100 of {windows.Count} windows." : "";
        return ToolResult.Ok($"{windows.Count} visible window(s). Use `id` with `action: \"capture\"`; each capture asks the user for approval for that window and brings it to the front.\n" +
                             string.Join("\n", lines) + note);
    }

    /// <summary>
    /// Stable grant key for one window. HWNDs are recycled, so the pid travels with the handle when the model supplies
    /// it; non-numeric ids (tests, custom adapters) are hashed rather than stored verbatim.
    /// </summary>
    public static string? WindowKey(JsonObject args)
    {
        if (ActionOf(args) != "capture") return null;
        var id = Args.Optional(args, "id");
        if (string.IsNullOrWhiteSpace(id)) return null;
        var safeId = id.All(char.IsDigit)
            ? id
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..12].ToLowerInvariant();
        var pid = Args.Int(args, "pid");
        return pid is > 0 ? $"win:{safeId}:{pid.Value.ToString(CultureInfo.InvariantCulture)}" : $"win:{safeId}";
    }

    private static string ActionOf(JsonObject args)
    {
        var action = Args.Optional(args, "action")?.Trim().ToLowerInvariant();
        if (action is "list" or "capture") return action;
        return Args.Optional(args, "id") is { Length: > 0 } ? "capture" : "list";
    }
}
