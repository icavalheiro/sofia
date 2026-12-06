using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Sofia.Server.Data;
using Sofia.Server.Domain;
using Sofia.Server.Godot;
using Sofia.Server.Infrastructure;
using Sofia.Server.Tools;

namespace Sofia.Server.Tests;

public sealed class GodotToolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sofia-godot-tests", Guid.NewGuid().ToString("n"));

    public GodotToolTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private sealed class Fixture : IDisposable
    {
        public required SofiaDb Db { get; init; }
        public required GodotEngine Engine { get; init; }
        public required GodotBridge Bridge { get; init; }
        public required GodotBridgeInstaller Installer { get; init; }
        public required GodotTool Tool { get; init; }
        public required GodotEditorTool EditorTool { get; init; }
        public required ToolContext Context { get; init; }

        public void Dispose() => Db.Dispose();
    }

    private Fixture Create(string cwd, Action<ServerConfig>? configure = null)
    {
        var dataDir = Path.Combine(_root, "data");
        Directory.CreateDirectory(dataDir);
        var db = new SofiaDb(Path.Combine(dataDir, "sofia.sqlite"));
        var config = db.GetConfig();
        config.GodotBridgePort = 0;
        config.GodotPath = Path.Combine(_root, "does-not-exist", "godot");
        configure?.Invoke(config);
        db.SaveConfig(config);

        var options = new SofiaOptions { DataDir = dataDir };
        var engine = new GodotEngine(db, options, NullLogger<GodotEngine>.Instance);
        var bridge = new GodotBridge(db, options, NullLogger<GodotBridge>.Instance);
        var installer = new GodotBridgeInstaller(bridge, engine, NullLogger<GodotBridgeInstaller>.Instance);
        var session = new Session { Id = "s1", WorkspaceId = "ws", Agent = "build" };
        var context = new ToolContext
        {
            Session = session,
            Workspace = new Workspace { Id = "ws", Kind = "folder", Path = cwd },
            Cwd = cwd,
            Message = null!,
            Call = null!,
            Config = db.GetConfig(),
            Changes = null!,
            Host = null!,
        };
        return new Fixture
        {
            Db = db,
            Engine = engine,
            Bridge = bridge,
            Installer = installer,
            Tool = new GodotTool(engine),
            EditorTool = new GodotEditorTool(engine, bridge, installer),
            Context = context,
        };
    }

    private static string Project(string parent, string name)
    {
        var path = Path.Combine(parent, name);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "project.godot"),
            "config_version=5\n\n[application]\n\nconfig/name=\"" + name + "\"\nrun/main_scene=\"res://main.tscn\"\n");
        return path;
    }

    private static Task<ToolResult> Run(ITool tool, ToolContext ctx, string json) =>
        tool.ExecuteAsync(ctx, Args.Parse(json), CancellationToken.None);

    [Fact]
    public async Task UnknownActionListsTheAvailableOnes()
    {
        using var fixture = Create(_root);
        var result = await Run(fixture.Tool, fixture.Context, """{"action":"nope"}""");
        Assert.True(result.IsError);
        Assert.Contains("list_projects", result.Output);
    }

    [Fact]
    public async Task VersionWithoutAnEngineExplainsHowToFixIt()
    {
        using var fixture = Create(_root);
        var result = await Run(fixture.Tool, fixture.Context, """{"action":"version"}""");
        Assert.True(result.IsError);
        Assert.Contains("Godot executable not found", result.Output);
    }

    [Fact]
    public async Task ListProjectsFindsTheDirectoryAndNestedProjects()
    {
        using var fixture = Create(_root);
        Project(_root, "game-a");
        Project(Path.Combine(_root, "nested"), "game-b");

        var result = await Run(fixture.Tool, fixture.Context, $$"""{"action":"list_projects","directory":{{Json(_root)}},"recursive":true}""");
        Assert.False(result.IsError);
        Assert.Contains("game-a", result.Output);
        Assert.Contains("game-b", result.Output);
    }

    [Fact]
    public void ResolveProjectWalksUpAndExplainsFailures()
    {
        var project = Project(_root, "game");
        var sub = Path.Combine(project, "scenes", "levels");
        Directory.CreateDirectory(sub);

        var (resolved, error) = GodotEngine.ResolveProject(sub, _root);
        Assert.Null(error);
        Assert.Equal(Path.GetFullPath(project), Path.GetFullPath(resolved!));

        var (missing, missingError) = GodotEngine.ResolveProject(_root, _root);
        Assert.Null(missing);
        Assert.Contains("not a Godot project", missingError);
    }

    [Fact]
    public void ResolveExecutablePathAcceptsAnInstallFolder()
    {
        var folder = Path.Combine(_root, "godot-install");
        Directory.CreateDirectory(folder);
        var exe = Path.Combine(folder, "Godot_v4.7.2-stable_mono_win64.exe");
        File.WriteAllText(exe, "");
        Assert.Equal(exe, GodotEngine.ResolveExecutablePath(folder));
        Assert.Equal(exe, GodotEngine.ResolveExecutablePath(exe));
        Assert.Equal(Path.Combine(_root, "missing"), GodotEngine.ResolveExecutablePath(Path.Combine(_root, "missing")));
    }

    [Fact]
    public void ParseOperationOutputReadsTheMachineLine()
    {
        var ok = GodotEngine.ParseOperationOutput(0,
            "Godot Engine v4.7.2.stable.mono.official\n[INFO] position = (64.0, 32.0)\n__SOFIA__ {\"ok\":true,\"data\":{\"scene\":\"res://main.tscn\"}}",
            "");
        Assert.True(ok.Ok);
        Assert.Equal("res://main.tscn", ok.Data!["scene"]!.GetValue<string>());
        Assert.Contains("[INFO]", ok.Log);

        var failed = GodotEngine.ParseOperationOutput(1, "__SOFIA__ {\"ok\":false,\"error\":\"Scene file does not exist\"}", "");
        Assert.False(failed.Ok);
        Assert.Equal("Scene file does not exist", failed.Error);

        var crashed = GodotEngine.ParseOperationOutput(139, "", "Segmentation fault");
        Assert.False(crashed.Ok);
        Assert.Contains("without a result", crashed.Error);
        Assert.Contains("Segmentation fault", crashed.Error);
    }

    [Fact]
    public void ProjectFilePatchingTouchesOnlyTheEnabledList()
    {
        string[] lines =
        [
            "config_version=5",
            "",
            "[application]",
            "",
            "config/name=\"Demo\"",
            "",
            "[editor_plugins]",
            "",
            "enabled=PackedStringArray(\"res://addons/other/plugin.cfg\")",
            "",
            "[rendering]",
            "",
            "renderer/rendering_method=\"gl_compatibility\"",
        ];

        var enabled = GodotBridgeInstaller.SetPluginEnabled(lines, GodotBridgeInstaller.PluginResPath, true);
        Assert.Equal(["res://addons/other/plugin.cfg", GodotBridgeInstaller.PluginResPath],
            GodotBridgeInstaller.ReadEnabledPlugins(enabled));
        Assert.Equal("config_version=5", enabled[0]);
        Assert.Equal("renderer/rendering_method=\"gl_compatibility\"", enabled[^1]);
        Assert.Equal(lines.Length, enabled.Length);

        var again = GodotBridgeInstaller.SetPluginEnabled(enabled, GodotBridgeInstaller.PluginResPath, true);
        Assert.Equal(enabled, again);

        var removed = GodotBridgeInstaller.SetPluginEnabled(enabled, GodotBridgeInstaller.PluginResPath, false);
        Assert.Equal(["res://addons/other/plugin.cfg"], GodotBridgeInstaller.ReadEnabledPlugins(removed));
        Assert.Equal(lines, removed);
    }

    [Fact]
    public void ProjectFilePatchingAddsTheSectionWhenMissing()
    {
        string[] lines = ["config_version=5", "", "[application]", "", "config/name=\"Demo\""];
        var patched = GodotBridgeInstaller.SetPluginEnabled(lines, GodotBridgeInstaller.PluginResPath, true);
        Assert.Contains("[editor_plugins]", patched);
        Assert.Equal([GodotBridgeInstaller.PluginResPath], GodotBridgeInstaller.ReadEnabledPlugins(patched));

        var disabled = GodotBridgeInstaller.SetPluginEnabled(patched, GodotBridgeInstaller.PluginResPath, false);
        Assert.Empty(GodotBridgeInstaller.ReadEnabledPlugins(disabled));
    }

    [Fact]
    public void InstallWritesTheAddonAndEnablesItIdempotently()
    {
        using var fixture = Create(_root);
        var project = Project(_root, "game");

        var first = fixture.Installer.Install(project);
        Assert.True(first.ProjectFileChanged);
        Assert.True(fixture.Installer.IsInstalled(project));
        foreach (var file in new[] { "plugin.cfg", "plugin.gd", "commands.gd", "bridge.json" })
            Assert.True(File.Exists(Path.Combine(first.AddonDir, file)), $"{file} missing");
        Assert.True(File.Exists(Path.Combine(project, "project.godot.sofia.bak")));

        var bridgeConfig = JsonNode.Parse(File.ReadAllText(Path.Combine(first.AddonDir, "bridge.json")))!.AsObject();
        Assert.Equal(first.Port, bridgeConfig["port"]!.GetValue<int>());
        Assert.Equal(16 * 2, bridgeConfig["token"]!.GetValue<string>().Length);

        var second = fixture.Installer.Install(project);
        Assert.False(second.ProjectFileChanged);

        var projectText = File.ReadAllText(Path.Combine(project, "project.godot"));
        Assert.Contains("config/name=\"game\"", projectText);
        Assert.Single(GodotBridgeInstaller.ReadEnabledPlugins(projectText.Split('\n')));

        var (removed, changed, _) = fixture.Installer.Uninstall(project);
        Assert.True(removed);
        Assert.True(changed);
        Assert.False(Directory.Exists(first.AddonDir));
        Assert.Empty(GodotBridgeInstaller.ReadEnabledPlugins(File.ReadAllText(Path.Combine(project, "project.godot")).Split('\n')));
    }

    [Fact]
    public async Task EditorToolExplainsAMissingBridge()
    {
        var project = Project(_root, "game");
        using var fixture = Create(project);

        var status = await Run(fixture.EditorTool, fixture.Context, "{\"action\":\"status\"}");
        Assert.False(status.IsError);
        Assert.Contains("installed and enabled: no", status.Output);

        var tree = await Run(fixture.EditorTool, fixture.Context, """{"action":"tree"}""");
        Assert.True(tree.IsError);
        Assert.Contains("action 'install'", tree.Output);
    }

    private static string Json(string value) => System.Text.Json.JsonSerializer.Serialize(value);
}
