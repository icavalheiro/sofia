using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sofia.Server.Godot;
using Sofia.Server.Infrastructure;

namespace Sofia.Server.Tools;

/// <summary>
/// Godot engine + project control and headless scene-file editing. Every scene operation runs a bundled GDScript in
/// a headless Godot (`--headless --path … --script …`), the same technique the Godot MCP uses, but with timeouts,
/// real failure signals (exit code + a machine readable result line) and typed property values.
/// </summary>
public sealed class GodotTool(GodotEngine engine) : ITool
{
    private static readonly string[] Actions =
    [
        "version", "list_projects", "project_info", "launch_editor", "editors", "run", "stop", "output",
        "create_scene", "add_node", "set_property", "remove_node", "tree", "load_sprite", "save_scene",
        "export_mesh_library", "get_uid", "resave_resources",
    ];

    private static readonly string[] SceneActions =
    [
        "create_scene", "add_node", "set_property", "remove_node", "tree", "load_sprite", "save_scene",
        "export_mesh_library", "get_uid", "resave_resources",
    ];

    public string Name => "godot";

    public string Description =>
        "Control a Godot 4 project and its scene files. Actions: version · list_projects (directory, recursive) · "
        + "project_info (project) · launch_editor (project) · editors · run (project, scene?, headless?, args?) · stop · "
        + "output (tail) · create_scene (scene, type, name?, properties?) · add_node (scene, parent?, type, name?, properties?) · "
        + "set_property (scene, node, properties) · remove_node (scene, node) · tree (scene, depth?, max_nodes?, with_properties?) · "
        + "load_sprite (scene, node, texture) · save_scene (scene, new_path?) · export_mesh_library (scene, output, mesh_items?) · "
        + "get_uid (file) · resave_resources. These run headless against the scene FILES; use godot_editor to edit the scene "
        + "open in the running editor. `project` defaults to the workspace folder. Property values accept typed forms such as "
        + "\"Vector2(64, 32)\", \"Color(1,0,0,1)\", \"NodePath(\\\"../Player\\\")\", res:// resource paths, or "
        + "{\"__type\":\"Vector2\",\"value\":[64,32]}.";

    public ToolKind Kind => ToolKind.Execute;

    public JsonObject Parameters => Schema.Object(
        ("action", Schema.Enum("What to do.", Actions), true),
        ("project", Schema.String("Godot project directory; defaults to the workspace folder, and a subfolder inside a project also resolves."), false),
        ("directory", Schema.String("list_projects: directory to search (default: workspace folder)."), false),
        ("recursive", Schema.Boolean("list_projects: also search subfolders (default false)."), false),
        ("scene", Schema.String("Scene path inside the project, e.g. res://levels/level_1.tscn or levels/level_1.tscn."), false),
        ("new_path", Schema.String("save_scene: save a variant to this path instead of overwriting."), false),
        ("parent", Schema.String("add_node: parent node path in the scene (default: root)."), false),
        ("node", Schema.String("Node path in the scene, e.g. root/Player or Player/Sprite2D."), false),
        ("type", Schema.String("create_scene/add_node: built-in node class or project class_name."), false),
        ("name", Schema.String("Name for the created scene root or node (defaults to the type)."), false),
        ("properties", Schema.AnyObject("Property values keyed by property name (typed forms allowed)."), false),
        ("texture", Schema.String("load_sprite: texture path inside the project."), false),
        ("output", Schema.String("export_mesh_library: output .res/.tres path inside the project."), false),
        ("mesh_items", Schema.Array("export_mesh_library: only export these root child names.", Schema.String("Node name.")), false),
        ("file", Schema.String("get_uid: file path inside the project."), false),
        ("headless", Schema.Boolean("run: start the game without a window (default false)."), false),
        ("args", Schema.Array("run: extra Godot arguments, e.g. --quit-after 60.", Schema.String("Argument.")), false),
        ("depth", Schema.Integer("tree: how deep to walk (default 6)."), false),
        ("max_nodes", Schema.Integer("tree: node budget (default 400)."), false),
        ("with_properties", Schema.Boolean("tree: include serializable properties per node."), false),
        ("tail", Schema.Integer("output: how many recent lines to return (default 200)."), false),
        ("timeout", Schema.Integer("Operation timeout in seconds (default 120, max 600)."), false));

    public string Summarize(JsonObject args)
    {
        var action = Args.Optional(args, "action") ?? "";
        var target = Args.Optional(args, "scene", "project", "directory", "file") ?? "";
        return $"{action} {Text.FirstLine(target, 100)}".Trim();
    }

    public async Task<ToolResult> ExecuteAsync(ToolContext ctx, JsonObject args, CancellationToken ct)
    {
        var action = Args.Required(args, "action").ToLowerInvariant();
        if (!Actions.Contains(action))
            return ToolResult.Fail($"Unknown action '{action}'. Actions: {string.Join(", ", Actions)}.");

        try
        {
            return action switch
            {
                "version" => await VersionAsync(ctx, ct),
                "list_projects" => ListProjects(ctx, args),
                "project_info" => await ProjectInfoAsync(ctx, args, ct),
                "launch_editor" => LaunchEditor(ctx, args),
                "editors" => Editors(ctx),
                "run" => Run(ctx, args),
                "stop" => Stop(ctx),
                "output" => Output(ctx, args),
                _ when SceneActions.Contains(action) => await SceneOperationAsync(ctx, args, action, ct),
                _ => ToolResult.Fail($"Action '{action}' is not available."),
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException ex)
        {
            return ToolResult.Fail(ex.Message);
        }
        catch (Exception ex)
        {
            return ToolResult.Fail($"Godot {action} failed: {ex.Message}");
        }
    }

    private async Task<ToolResult> VersionAsync(ToolContext ctx, CancellationToken ct)
    {
        var (version, error) = await engine.VersionAsync(ct);
        if (version is null) return ToolResult.Fail(error ?? "Godot is not available.");
        var path = engine.Resolve() ?? "?";
        return ToolResult.Ok($"Godot {version.Raw}\nExecutable: {path}");
    }

    private ToolResult ListProjects(ToolContext ctx, JsonObject args)
    {
        var directory = Args.Optional(args, "directory") ?? ctx.Cwd;
        var recursive = Args.Bool(args, "recursive");
        string full;
        try { full = Path.GetFullPath(Path.IsPathRooted(directory) ? directory : Path.Combine(ctx.Cwd, directory)); }
        catch (Exception ex) { return ToolResult.Fail($"Invalid directory '{directory}': {ex.Message}"); }
        if (!Directory.Exists(full)) return ToolResult.Fail($"Directory does not exist: {full}");

        var projects = engine.ListProjects(full, recursive);
        if (projects.Count == 0)
            return ToolResult.Ok($"No Godot projects found in {full}{(recursive ? " (recursive)" : "")}. A project is a folder with project.godot.");
        var sb = new StringBuilder($"{projects.Count} Godot project(s) under {full}:\n");
        foreach (var project in projects) sb.Append("- ").Append(project.Path).Append("  (").Append(project.Name).Append(")\n");
        return ToolResult.Ok(Text.Truncate(sb.ToString().TrimEnd(), ctx.Config.MaxToolOutput));
    }

    private async Task<ToolResult> ProjectInfoAsync(ToolContext ctx, JsonObject args, CancellationToken ct)
    {
        var (project, error) = Project(ctx, args);
        if (project is null) return ToolResult.Fail(error!);
        var (version, versionError) = await engine.VersionAsync(ct);
        var info = engine.ProjectInfo(project, version);
        var sb = new StringBuilder();
        sb.Append("Project: ").AppendLine(info.Name);
        sb.Append("Path: ").AppendLine(info.Path);
        sb.Append("Engine: ").AppendLine(version?.Raw ?? versionError ?? "unknown");
        sb.Append("Main scene: ").AppendLine(info.MainScene ?? "(not set)");
        sb.Append("Renderer: ").AppendLine(info.Renderer ?? "(default)");
        sb.Append("Scenes: ").Append(info.Scenes).Append(" · scripts: ").Append(info.Scripts)
          .Append(" · resources: ").Append(info.Resources).Append(" · assets: ").Append(info.Assets);
        return ToolResult.Ok(Text.Truncate(sb.ToString(), ctx.Config.MaxToolOutput));
    }

    private ToolResult LaunchEditor(ToolContext ctx, JsonObject args)
    {
        var (project, error) = Project(ctx, args);
        if (project is null) return ToolResult.Fail(error!);
        var (pid, failure) = engine.LaunchEditor(ctx.Session.Id, project);
        if (failure is not null) return ToolResult.Fail(failure);
        return ToolResult.Ok(
            $"Godot editor launched for {project} (pid {pid}).\n" +
            "Live scene editing: install the bridge with godot_editor install, then this editor connects to Sofia " +
            "automatically on the next start (restart it if the addon was just installed).");
    }

    private ToolResult Editors(ToolContext ctx)
    {
        var editors = engine.Editors();
        if (editors.Count == 0) return ToolResult.Ok("No Godot editor was started by this server.");
        var sb = new StringBuilder();
        foreach (var editor in editors)
        {
            var status = editor.Running ? "running" : "exited";
            var ended = editor.EndedAt is null ? "" : $" ended {editor.EndedAt:u}";
            sb.Append("- ").Append(editor.Project).Append(" · ").Append(status).Append(" · pid ").Append(editor.Pid).Append(ended).Append('\n');
        }
        return ToolResult.Ok(Text.Truncate(sb.ToString().TrimEnd(), ctx.Config.MaxToolOutput));
    }

    private ToolResult Run(ToolContext ctx, JsonObject args)
    {
        var (project, error) = Project(ctx, args);
        if (project is null) return ToolResult.Fail(error!);
        var scene = SceneArg(args);
        if (scene is not null && !File.Exists(ResolveInsideProject(project, scene)))
            return ToolResult.Fail($"Scene file does not exist: {scene}");

        var extra = args["args"] is JsonArray array
            ? array.Select(node => node?.GetValue<string>() ?? "").Where(value => value.Length > 0).ToList()
            : [];
        var (run, failure) = engine.StartRun(ctx.Session.Id, project, scene, Args.Bool(args, "headless"), extra);
        if (failure is not null) return ToolResult.Fail(failure);
        return ToolResult.Ok(
            $"Godot project started (pid {run!.Pid}, status {run.Status}).\n" +
            $"Read the output with action 'output' (tail) and stop it with action 'stop'.");
    }

    private ToolResult Stop(ToolContext ctx)
    {
        var run = engine.StopRun(ctx.Session.Id);
        if (run is null) return ToolResult.Ok("No Godot game process is running in this conversation.");
        var (_, output) = engine.RunOutput(ctx.Session.Id, 40);
        var text = $"Stopped the Godot run for {run.Project} (pid {run.Pid}).";
        if (output.Length > 0) text += "\n\nLast output:\n" + output;
        return ToolResult.Ok(Text.Truncate(text, ctx.Config.MaxToolOutput));
    }

    private ToolResult Output(ToolContext ctx, JsonObject args)
    {
        var tail = Math.Clamp(Args.Int(args, "tail") ?? 200, 1, 2000);
        var (run, output) = engine.RunOutput(ctx.Session.Id, tail);
        if (run is null) return ToolResult.Ok("No Godot game process was started in this conversation.");
        var header = $"{run.Project} · {run.Status} · pid {run.Pid}"
            + (run.ExitCode is null ? "" : $" · exit {run.ExitCode}")
            + $" · started {run.StartedAt:u}";
        var text = output.Length == 0 ? $"{header}\n(no output yet)" : $"{header}\n\n{output}";
        return ToolResult.Ok(Text.Truncate(text, ctx.Config.MaxToolOutput));
    }

    private async Task<ToolResult> SceneOperationAsync(ToolContext ctx, JsonObject args, string action, CancellationToken ct)
    {
        var (project, error) = Project(ctx, args);
        if (project is null) return ToolResult.Fail(error!);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(Args.Int(args, "timeout") ?? 120, 10, 600));

        var payload = new JsonObject();
        var scene = SceneArg(args);
        if (scene is not null) payload["scene_path"] = scene;
        switch (action)
        {
            case "create_scene":
                payload["root_node_type"] = Args.Required(args, "type", "root_node_type");
                if (Args.Optional(args, "name", "root_node_name") is { } rootName) payload["root_node_name"] = rootName;
                if (args["properties"] is JsonObject rootProperties) payload["properties"] = rootProperties.DeepClone();
                break;
            case "add_node":
                payload["node_type"] = Args.Required(args, "type", "node_type");
                payload["parent_node_path"] = Args.Optional(args, "parent", "parent_node_path") ?? "root";
                if (Args.Optional(args, "name", "node_name") is { } nodeName) payload["node_name"] = nodeName;
                if (args["properties"] is JsonObject nodeProperties) payload["properties"] = nodeProperties.DeepClone();
                break;
            case "set_property":
                payload["node_path"] = Args.Required(args, "node", "node_path");
                if (args["properties"] is not JsonObject setProperties || setProperties.Count == 0)
                    return ToolResult.Fail("set_property needs a non-empty 'properties' object.");
                payload["properties"] = setProperties.DeepClone();
                break;
            case "remove_node":
                payload["node_path"] = Args.Required(args, "node", "node_path");
                break;
            case "tree":
                payload["depth"] = Math.Clamp(Args.Int(args, "depth") ?? 6, 1, 32);
                payload["max_nodes"] = Math.Clamp(Args.Int(args, "max_nodes") ?? 400, 1, 5000);
                payload["properties"] = Args.Bool(args, "with_properties");
                break;
            case "load_sprite":
                payload["node_path"] = Args.Required(args, "node", "node_path");
                payload["texture_path"] = Args.Required(args, "texture", "texture_path");
                break;
            case "save_scene":
                if (Args.Optional(args, "new_path") is { } newPath) payload["new_path"] = newPath;
                break;
            case "export_mesh_library":
                payload["output_path"] = Args.Required(args, "output", "output_path");
                if (args["mesh_items"] is JsonArray items) payload["mesh_item_names"] = items.DeepClone();
                break;
            case "get_uid":
                payload["file_path"] = Args.Required(args, "file", "file_path");
                break;
        }

        if (action is not ("resave_resources" or "get_uid") && !payload.ContainsKey("scene_path"))
            return ToolResult.Fail($"'{action}' needs 'scene' (the scene path inside the project).");

        var result = await engine.RunOperationAsync(project, action, payload, timeout, ct);
        if (!result.Ok) return ToolResult.Fail(result.Error ?? "The Godot operation failed.");

        var data = result.Data ?? new JsonObject();
        var headline = Headline(action, data);
        var warnings = data["warnings"] as JsonArray;
        var body = new StringBuilder(headline);
        if (warnings is { Count: > 0 })
        {
            body.Append("\nWarnings:");
            foreach (var warning in warnings) body.Append("\n- ").Append(warning?.GetValue<string>());
        }
        var extra = DataSummary(action, data);
        if (extra.Length > 0) body.Append('\n').Append(extra);
        var log = RelevantLog(result.Log);
        if (log.Length > 0) body.Append("\n\nGodot output:\n").Append(log);
        return ToolResult.Ok(Text.Truncate(body.ToString(), ctx.Config.MaxToolOutput));
    }

    private static string Headline(string action, JsonObject data) => action switch
    {
        "create_scene" => $"Created scene {data["scene"]?.GetValue<string>()} (root {data["root_name"]?.GetValue<string>()} of type {data["root_type"]?.GetValue<string>()}).",
        "add_node" => $"Added {data["type"]?.GetValue<string>()} '{data["name"]?.GetValue<string>()}' at {data["node_path"]?.GetValue<string>()} in {data["scene"]?.GetValue<string>()}.",
        "set_property" => $"Updated {data["node"]?.GetValue<string>()} in {data["scene"]?.GetValue<string>()}.",
        "remove_node" => $"Removed {data["removed"]?.GetValue<string>()} from {data["scene"]?.GetValue<string>()}.",
        "tree" => $"Scene {data["scene"]?.GetValue<string>()} ({data["nodes"]?.GetValue<int>()} nodes).",
        "load_sprite" => $"Set {data["texture"]?.GetValue<string>()} on {data["node"]?.GetValue<string>()} in {data["scene"]?.GetValue<string>()}.",
        "save_scene" => $"Saved {data["saved"]?.GetValue<string>()}.",
        "export_mesh_library" => $"Exported MeshLibrary to {data["output"]?.GetValue<string>()}.",
        "get_uid" => data["exists"]?.GetValue<bool>() == false
            ? $"{data["file"]?.GetValue<string>()} has no UID yet."
            : $"UID of {data["file"]?.GetValue<string>()}: {data["uid"]?.GetValue<string>()}",
        "resave_resources" => "Resaved project resources.",
        _ => action,
    };

    private static string DataSummary(string action, JsonObject data)
    {
        switch (action)
        {
            case "tree":
                return data["root"] is JsonObject root ? FormatNode(root, 0) : "";
            case "export_mesh_library":
                return data["items"] is JsonArray items ? "Items: " + string.Join(", ", items.Select(i => i?.GetValue<string>())) : "";
            case "resave_resources":
                return string.Join(" · ", data.Select(pair => $"{pair.Key}={pair.Value?.ToJsonString()}"));
            case "save_scene":
                return data["absolute_path"]?.GetValue<string>() is { Length: > 0 } path ? path : "";
            default:
                return "";
        }
    }

    internal static string FormatNode(JsonObject node, int depth)
    {
        var sb = new StringBuilder();
        sb.Append(new string(' ', depth * 2))
          .Append(node["name"]?.GetValue<string>())
          .Append(" (").Append(node["type"]?.GetValue<string>()).Append(')');
        var path = node["path"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(path)) sb.Append(" [").Append(path).Append(']');
        if (node["properties"] is JsonObject properties && properties.Count > 0)
        {
            sb.Append('\n').Append(new string(' ', depth * 2 + 2)).Append("properties: ");
            sb.Append(string.Join(", ", properties.Select(p => $"{p.Key}={p.Value?.ToJsonString()}")));
        }
        if (node["truncated"]?.GetValue<bool>() == true) sb.Append(" … (truncated)");
        if (node["children"] is JsonArray children)
            foreach (var child in children.OfType<JsonObject>())
                sb.Append('\n').Append(FormatNode(child, depth + 1));
        return sb.ToString();
    }

    private static string RelevantLog(string log)
    {
        if (string.IsNullOrWhiteSpace(log)) return "";
        var lines = log.Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .Where(line => line.Length > 0)
            .ToList();
        if (lines.Count <= 25) return string.Join('\n', lines);
        return string.Join('\n', lines.Take(10)) + "\n…\n" + string.Join('\n', lines.TakeLast(15));
    }

    private (string? Project, string? Error) Project(ToolContext ctx, JsonObject args)
    {
        return GodotEngine.ResolveProject(Args.Optional(args, "project"), ctx.Cwd);
    }

    private static string? SceneArg(JsonObject args)
    {
        var scene = Args.Optional(args, "scene", "scene_path");
        return string.IsNullOrWhiteSpace(scene) ? null : scene;
    }

    private static string ResolveInsideProject(string project, string path)
    {
        if (path.StartsWith("res://", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(project, path["res://".Length..].Replace('/', Path.DirectorySeparatorChar));
        return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(project, path));
    }
}
