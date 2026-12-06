using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sofia.Server.Godot;
using Sofia.Server.Infrastructure;

namespace Sofia.Server.Tools;

/// <summary>
/// Drives the Godot editor that is already open on a project, through the `sofia_bridge` addon and a loopback TCP
/// connection: reads the edited scene (including unsaved changes), adds/removes/duplicates nodes and sets typed
/// properties with real editor undo entries, saves/reloads/closes scenes and starts/stops the running scene.
/// </summary>
public sealed class GodotEditorTool(GodotEngine engine, GodotBridge bridge, GodotBridgeInstaller installer) : ITool
{
    private static readonly string[] Actions =
    [
        "status", "install", "uninstall", "open_scene", "scenes", "tree", "node", "add_node", "set_property",
        "delete_node", "duplicate_node", "select", "save", "reload", "close_scene", "play", "stop_play",
    ];

    public string Name => "godot_editor";

    public string Description =>
        "Edit the scene that is OPEN in the Godot editor (live, including unsaved changes; every change is undoable "
        + "with Ctrl+Z). Requires the bridge addon: run action 'install' once per project, then restart the editor. "
        + "Actions: status · install · uninstall · open_scene (scene) · scenes · tree (depth?, max_nodes?, with_properties?) · "
        + "node (node, with_properties?) · add_node (parent?, type, name?, properties?) · set_property (node, properties) · "
        + "delete_node (node) · duplicate_node (node, name?) · select (node) · save (scene?) · reload (scene?) · close_scene · "
        + "play (mode: main|current|scene, scene?) · stop_play. Prefer this over the headless 'godot' tool when the editor is "
        + "open: it edits what the user sees and never fights the editor over the .tscn file.";

    public ToolKind Kind => ToolKind.Write;

    public JsonObject Parameters => Schema.Object(
        ("action", Schema.Enum("What to do.", Actions), true),
        ("project", Schema.String("Godot project directory; defaults to the workspace folder."), false),
        ("scene", Schema.String("Scene path inside the project (open_scene/save/reload/play)."), false),
        ("node", Schema.String("Node path in the edited scene, e.g. root/Player or Player/Sprite2D."), false),
        ("parent", Schema.String("add_node: parent node path (default: root)."), false),
        ("type", Schema.String("add_node: built-in node class or project class_name."), false),
        ("name", Schema.String("add_node/duplicate_node: name for the new node."), false),
        ("properties", Schema.AnyObject("Property values keyed by property name (typed forms allowed)."), false),
        ("depth", Schema.Integer("tree: how deep to walk (default 6)."), false),
        ("max_nodes", Schema.Integer("tree: node budget (default 400)."), false),
        ("with_properties", Schema.Boolean("Include serializable properties (default false for tree, true for node)."), false),
        ("mode", Schema.Enum("play: what to run.", "main", "current", "scene"), false),
        ("timeout", Schema.Integer("Bridge timeout in seconds (default 30, max 300)."), false));

    public string Summarize(JsonObject args)
    {
        var action = Args.Optional(args, "action") ?? "";
        var target = Args.Optional(args, "node", "scene", "type", "project") ?? "";
        return $"{action} {Text.FirstLine(target, 100)}".Trim();
    }

    public async Task<ToolResult> ExecuteAsync(ToolContext ctx, JsonObject args, CancellationToken ct)
    {
        var action = Args.Required(args, "action").ToLowerInvariant();
        if (!Actions.Contains(action))
            return ToolResult.Fail($"Unknown action '{action}'. Actions: {string.Join(", ", Actions)}.");

        var (project, error) = GodotEngine.ResolveProject(Args.Optional(args, "project"), ctx.Cwd);
        if (project is null) return ToolResult.Fail(error!);

        try
        {
            var timeout = TimeSpan.FromSeconds(Math.Clamp(Args.Int(args, "timeout") ?? 30, 5, 300));
            switch (action)
            {
                case "status":
                    return await StatusAsync(ctx, project, timeout, ct);
                case "install":
                    return Install(ctx, project);
                case "uninstall":
                    return Uninstall(ctx, project);
            }

            var (op, parameters) = Payload(ctx, args, action);
            var response = await bridge.RequestAsync(project, op, parameters, timeout, ct);
            if (!response.Ok)
                return ToolResult.Fail($"{response.ErrorCode ?? "error"}: {response.Error ?? "the Godot editor refused the operation."}");
            return ToolResult.Ok(Text.Truncate(Format(action, response.Result ?? new JsonObject()), ctx.Config.MaxToolOutput));
        }
        catch (GodotBridgeNotConnectedException ex)
        {
            return ToolResult.Fail(ex.Message + "\n\n" + Diagnostics(project));
        }
        catch (TimeoutException ex)
        {
            return ToolResult.Fail(ex.Message + " The editor may be busy (a modal dialog or a long import is open).");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult.Fail($"godot_editor {action} failed: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ local actions

    private async Task<ToolResult> StatusAsync(ToolContext ctx, string project, TimeSpan timeout, CancellationToken ct)
    {
        var installed = installer.IsInstalled(project);
        var session = bridge.Session(project);
        var (editorRunning, editorPid, editorOutput) = engine.EditorStatus(project);
        var sb = new StringBuilder();
        sb.Append("Project: ").AppendLine(project);
        sb.Append("Bridge addon installed and enabled: ").AppendLine(installed ? "yes" : "no");
        sb.Append("Bridge listener: 127.0.0.1:").Append(bridge.ActualPort);
        if (bridge.ListenerError is not null) sb.Append(" (").Append(bridge.ListenerError).Append(')');
        sb.AppendLine();
        sb.Append("Editor started by Sofia: ").AppendLine(editorRunning ? $"running (pid {editorPid})" : "no");
        if (session is null)
        {
            sb.AppendLine("Editor bridge: not connected.");
        }
        else
        {
            sb.Append("Editor bridge: connected (").Append(session.Engine).Append(", addon ").Append(session.Plugin)
              .Append(", since ").Append(session.ConnectedAt.ToString("u")).AppendLine(").");
            try
            {
                var response = await bridge.RequestAsync(project, "editor.status", new JsonObject(), timeout, ct);
                if (response.Ok && response.Result is { } status) sb.Append(FormatStatus(status));
                else sb.Append("Editor status failed: ").AppendLine(response.Error);
            }
            catch (Exception ex) when (ex is TimeoutException or GodotBridgeNotConnectedException)
            {
                sb.AppendLine("Editor status unavailable: " + ex.Message);
            }
        }
        if (editorOutput.Length > 0) sb.Append("\nEditor output (tail):\n").Append(editorOutput);
        return ToolResult.Ok(Text.Truncate(sb.ToString().TrimEnd(), ctx.Config.MaxToolOutput));
    }

    private ToolResult Install(ToolContext ctx, string project)
    {
        if (bridge.ListenerError is not null)
            return ToolResult.Fail("The Godot bridge listener is not running: " + bridge.ListenerError);

        var result = installer.Install(project);
        var sb = new StringBuilder();
        sb.AppendLine($"Installed the Sofia bridge in {project}.");
        sb.AppendLine($"Addon: {result.AddonDir}");
        sb.AppendLine($"Bridge: 127.0.0.1:{result.Port} (token stored in bridge.json)");
        sb.AppendLine(result.ProjectFileChanged
            ? $"project.godot: enabled {result.PluginPath} (backup at project.godot.sofia.bak)."
            : $"project.godot: {result.PluginPath} was already enabled.");
        if (result.RestartRequired)
        {
            sb.AppendLine(result.EditorOpen
                ? "The editor is running: RESTART it (or reopen the project) so the addon loads. An open editor may also "
                  + "overwrite project.godot when it saves settings, so restart before making more changes."
                : "Start the editor (godot launch_editor) so the addon loads and connects.");
        }
        sb.Append("Next: godot_editor action 'status' to confirm the connection.");
        return ToolResult.Ok(Text.Truncate(sb.ToString(), ctx.Config.MaxToolOutput));
    }

    private ToolResult Uninstall(ToolContext ctx, string project)
    {
        var (removed, projectChanged, editorOpen) = installer.Uninstall(project);
        var sb = new StringBuilder();
        sb.AppendLine(removed ? $"Removed the Sofia bridge from {project}." : "The Sofia bridge was not installed.");
        if (projectChanged) sb.AppendLine("project.godot: the plugin was disabled (backup at project.godot.sofia.bak).");
        if (editorOpen) sb.AppendLine("The editor is still running: restart it to unload the addon.");
        return ToolResult.Ok(sb.ToString().TrimEnd());
    }

    private string Diagnostics(string project)
    {
        var installed = installer.IsInstalled(project);
        var (running, pid, _) = engine.EditorStatus(project);
        if (!installed)
            return $"The bridge addon is not installed for {project}. Run godot_editor with action 'install', then restart the editor.";
        if (!running)
            return "The bridge is installed but no editor was started by Sofia. Open the project with godot action 'launch_editor' "
                + "(or in the Godot editor) and retry.";
        return $"The editor (pid {pid}) is running but the addon has not connected. If it was installed after the editor started, "
            + "restart the editor; otherwise check the editor Output panel for [sofia] messages and that port "
            + $"{bridge.ActualPort} is free.";
    }

    // ------------------------------------------------------------------ remote actions

    private static (string Op, JsonObject Parameters) Payload(ToolContext ctx, JsonObject args, string action)
    {
        var parameters = new JsonObject();
        switch (action)
        {
            case "open_scene":
                parameters["path"] = Args.Required(args, "scene", "path");
                return ("scene.open", parameters);
            case "scenes":
                return ("editor.status", parameters);
            case "tree":
                parameters["depth"] = Math.Clamp(Args.Int(args, "depth") ?? 6, 1, 32);
                parameters["max_nodes"] = Math.Clamp(Args.Int(args, "max_nodes") ?? 400, 1, 5000);
                parameters["properties"] = Args.Bool(args, "with_properties");
                return ("scene.tree", parameters);
            case "node":
                parameters["path"] = Args.Optional(args, "node", "path") ?? "root";
                parameters["properties"] = !args.ContainsKey("with_properties") || Args.Bool(args, "with_properties");
                return ("scene.node", parameters);
            case "add_node":
                parameters["type"] = Args.Required(args, "type");
                parameters["parent"] = Args.Optional(args, "parent") ?? "root";
                if (Args.Optional(args, "name") is { } name) parameters["name"] = name;
                if (args["properties"] is JsonObject createProperties) parameters["properties"] = createProperties.DeepClone();
                return ("node.create", parameters);
            case "set_property":
                parameters["path"] = Args.Required(args, "node", "path");
                if (args["properties"] is not JsonObject setProperties || setProperties.Count == 0)
                    throw new ToolArgumentException("set_property needs a non-empty 'properties' object.");
                parameters["properties"] = setProperties.DeepClone();
                return ("node.set", parameters);
            case "delete_node":
                parameters["path"] = Args.Required(args, "node", "path");
                return ("node.delete", parameters);
            case "duplicate_node":
                parameters["path"] = Args.Required(args, "node", "path");
                if (Args.Optional(args, "name") is { } duplicateName) parameters["name"] = duplicateName;
                return ("node.duplicate", parameters);
            case "select":
                parameters["path"] = Args.Optional(args, "node", "path") ?? "root";
                return ("node.select", parameters);
            case "save":
                if (Args.Optional(args, "scene", "path") is { } savePath) parameters["path"] = savePath;
                return ("scene.save", parameters);
            case "reload":
                if (Args.Optional(args, "scene", "path") is { } reloadPath) parameters["path"] = reloadPath;
                return ("scene.reload", parameters);
            case "close_scene":
                return ("scene.close", parameters);
            case "play":
                parameters["mode"] = Args.Optional(args, "mode") ?? "current";
                if (Args.Optional(args, "scene", "path") is { } playPath) parameters["path"] = playPath;
                return ("play", parameters);
            case "stop_play":
                return ("play.stop", parameters);
            default:
                throw new ToolArgumentException($"Action '{action}' is not available.");
        }
    }

    private static string Format(string action, JsonObject result)
    {
        return action switch
        {
            "tree" => FormatTree(result),
            "add_node" => $"Added {result["type"]?.GetValue<string>()} '{result["name"]?.GetValue<string>()}' at {result["node_path"]?.GetValue<string>()}."
                + Warnings(result),
            "set_property" => $"Updated {result["node"]?.GetValue<string>()} in the editor." + Warnings(result),
            "delete_node" => $"Deleted {result["deleted"]?.GetValue<string>()} (undoable in the editor).",
            "duplicate_node" => $"Duplicated into {result["node_path"]?.GetValue<string>()} (undoable in the editor).",
            "select" => $"Selected {result["selected"]?.GetValue<string>()} ({result["type"]?.GetValue<string>()}) in the editor.",
            "save" => $"Saved {result["saved"]?.GetValue<string>()}.",
            "open_scene" => $"Opened {result["opened"]?.GetValue<string>()}.",
            "reload" => $"Reloaded {result["reloaded"]?.GetValue<string>()}.",
            "close_scene" => $"Closed {result["closed"]?.GetValue<string>()}.",
            "play" => $"Playing ({result["mode"]?.GetValue<string>()}): {result["scene"]?.GetValue<string>()}.",
            "stop_play" => "Stopped the running scene.",
            "scenes" => FormatStatus(result),
            _ => Pretty(result),
        };
    }

    private static string FormatTree(JsonObject result)
    {
        var sb = new StringBuilder();
        sb.Append("Scene ").Append(result["scene"]?.GetValue<string>())
          .Append(" (").Append(result["nodes"]?.GetValue<int>()).Append(" nodes, live editor state):");
        if (result["root"] is JsonObject root) sb.Append('\n').Append(GodotTool.FormatNode(root, 0));
        return sb.ToString();
    }

    private static string FormatStatus(JsonObject status)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Engine: " + status["engine"]?.GetValue<string>());
        sb.AppendLine("Edited scene: " + (status["edited_scene"]?.GetValue<string>() is { Length: > 0 } path ? path : "(none)"));
        if (status["dirty"]?.GetValue<bool>() == true) sb.AppendLine("Unsaved changes: yes");
        sb.AppendLine("Playing: " + (status["playing"]?.GetValue<bool>() == true ? "yes" : "no")
            + (status["playing_scene"]?.GetValue<string>() is { Length: > 0 } playing ? $" ({playing})" : ""));
        if (status["open_scenes"] is JsonArray open && open.Count > 0)
            sb.AppendLine("Open scenes: " + string.Join(", ", open.Select(s => s?.GetValue<string>())));
        if (status["unsaved_scenes"] is JsonArray unsaved && unsaved.Count > 0)
            sb.AppendLine("Unsaved scenes: " + string.Join(", ", unsaved.Select(s => s?.GetValue<string>())));
        if (status["selection"] is JsonArray selection && selection.Count > 0)
            sb.AppendLine("Selection: " + string.Join(", ", selection.Select(s => s?.GetValue<string>())));
        return sb.ToString();
    }

    private static string Warnings(JsonObject result)
    {
        if (result["warnings"] is not JsonArray warnings || warnings.Count == 0) return "";
        return "\nWarnings:\n- " + string.Join("\n- ", warnings.Select(w => w?.GetValue<string>()));
    }

    private static string Pretty(JsonObject value) =>
        value.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
}
