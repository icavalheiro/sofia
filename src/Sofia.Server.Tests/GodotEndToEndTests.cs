using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Sofia.Server.Data;
using Sofia.Server.Domain;
using Sofia.Server.Godot;
using Sofia.Server.Infrastructure;
using Sofia.Server.Tools;

namespace Sofia.Server.Tests;

/// <summary>
/// Real Godot 4 end-to-end check: every headless scene operation, then the live editor bridge (install, connect,
/// edit, save, play, uninstall). It needs a Godot 4 executable on PATH (or GODOT_PATH) and a desktop for the
/// editor window, so it only runs when <c>SOFIA_GODOT_E2E=1</c>; otherwise it is a no-op and CI stays green.
/// </summary>
[Trait("Category", "GodotE2E")]
public sealed class GodotEndToEndTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sofia-godot-e2e", Guid.NewGuid().ToString("n"));
    private string _project = "";
    private string _dataDir = "";
    private SofiaDb _db = null!;
    private GodotBridge _bridge = null!;
    private GodotEngine _engine = null!;
    private GodotTool _godot = null!;
    private GodotEditorTool _editor = null!;
    private ToolContext _context = null!;

    private static string? GodotPath =>
        ProcessRunner.FindOnPath("godot")
        ?? (Environment.GetEnvironmentVariable("GODOT_PATH") is { Length: > 0 } fromEnv
            ? GodotEngine.ResolveExecutablePath(fromEnv)
            : null);

    public Task InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("SOFIA_GODOT_E2E") != "1" || GodotPath is null) return Task.CompletedTask;

        _project = Path.Combine(_root, "game");
        _dataDir = Path.Combine(_root, "data");
        Directory.CreateDirectory(Path.Combine(_project, "scenes"));
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(Path.Combine(_project, "project.godot"), """
            config_version=5

            [application]

            config/name="Sofia Godot E2E"
            run/main_scene="res://scenes/main.tscn"
            config/features=PackedStringArray("4.7", "GL Compatibility")

            [rendering]

            renderer/rendering_method="gl_compatibility"
            """);
        File.WriteAllBytes(Path.Combine(_project, "icon.png"), Png(8, 8, 230, 140, 60));

        _db = new SofiaDb(Path.Combine(_dataDir, "sofia.sqlite"));
        var config = _db.GetConfig();
        config.GodotPath = GodotPath!;
        config.GodotBridgePort = 0;
        _db.SaveConfig(config);
        var options = new SofiaOptions { DataDir = _dataDir };
        _engine = new GodotEngine(_db, options, NullLogger<GodotEngine>.Instance);
        _bridge = new GodotBridge(_db, options, NullLogger<GodotBridge>.Instance);
        _bridge.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        var installer = new GodotBridgeInstaller(_bridge, _engine, NullLogger<GodotBridgeInstaller>.Instance);
        _godot = new GodotTool(_engine);
        _editor = new GodotEditorTool(_engine, _bridge, installer);
        _context = new ToolContext
        {
            Session = new Session { Id = "e2e", WorkspaceId = "e2e", Agent = "build" },
            Workspace = new Workspace { Id = "e2e", Kind = "folder", Path = _project },
            Cwd = _project,
            Message = null!,
            Call = null!,
            Config = _db.GetConfig(),
            Changes = null!,
            Host = null!,
        };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_engine is null) return;
        _engine.StopEditor(_project);
        await _engine.StopAsync(CancellationToken.None);
        await ((IAsyncDisposable)_bridge).DisposeAsync();
        _db.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private async Task<string> Step(ITool tool, string json)
    {
        var result = await tool.ExecuteAsync(_context, Args.Parse(json), CancellationToken.None);
        Assert.False(result.IsError, $"{json}\n{result.Output}");
        return result.Output;
    }

    [Fact]
    public async Task FileOperationsLiveEditorAndBridgeLifecycle()
    {
        if (Environment.GetEnvironmentVariable("SOFIA_GODOT_E2E") != "1")
            return;
        if (GodotPath is null)
            return;

        // --- headless scene tool ------------------------------------------------------
        Assert.Contains("Godot 4", await Step(_godot, """{"action":"version"}"""));
        Assert.Contains("game", await Step(_godot, """{"action":"project_info"}"""));

        var import = await ProcessRunner.ExecAsync(_engine.Resolve()!, ["--headless", "--path", _project, "--import"], _project,
            CancellationToken.None, TimeSpan.FromSeconds(240));
        Assert.True(import.ExitCode == 0, import.StdErr);

        await Step(_godot, """{"action":"create_scene","scene":"scenes/main.tscn","type":"Node2D","name":"Main"}""");
        var added = await Step(_godot, """
            {"action":"add_node","scene":"scenes/main.tscn","parent":"root","type":"Sprite2D","name":"Player",
             "properties":{"position":{"__type":"Vector2","value":[64,32]},"modulate":{"__type":"Color","value":[1,0,0,1]}}}
            """);
        Assert.Contains("Player", added);
        Assert.DoesNotContain("Warnings", added);
        await Step(_godot, """{"action":"load_sprite","scene":"scenes/main.tscn","node":"Player","texture":"res://icon.png"}""");
        await Step(_godot, """{"action":"add_node","scene":"scenes/main.tscn","parent":"Player","type":"Timer","name":"Cooldown","properties":{"wait_time":0.5,"one_shot":true}}""");

        var updated = await Step(_godot, """
            {"action":"set_property","scene":"scenes/main.tscn","node":"Player",
             "properties":{"scale":"Vector2(2, 2)","z_index":3}}
            """);
        Assert.DoesNotContain("Warnings", updated);
        var warned = await Step(_godot, """
            {"action":"set_property","scene":"scenes/main.tscn","node":"Player/Cooldown",
             "properties":{"wait_time":1.25,"not_a_property":1}}
            """);
        Assert.Contains("not_a_property", warned);

        var tree = await Step(_godot, """{"action":"tree","scene":"scenes/main.tscn","depth":4}""");
        Assert.Contains("Player", tree);
        Assert.Contains("Cooldown", tree);

        var sceneText = await File.ReadAllTextAsync(Path.Combine(_project, "scenes", "main.tscn"));
        Assert.Contains("position = Vector2(64, 32)", sceneText);
        Assert.Contains("scale = Vector2(2, 2)", sceneText);
        Assert.Contains("wait_time = 1.25", sceneText);

        await Step(_godot, """{"action":"save_scene","scene":"scenes/main.tscn","new_path":"scenes/variant.tscn"}""");
        await Step(_godot, """{"action":"remove_node","scene":"scenes/variant.tscn","node":"Player/Cooldown"}""");
        Assert.DoesNotContain("Cooldown", await File.ReadAllTextAsync(Path.Combine(_project, "scenes", "variant.tscn")));
        await Step(_godot, """{"action":"get_uid","file":"scenes/main.tscn"}""");
        await Step(_godot, """{"action":"resave_resources"}""");

        await Step(_godot, """{"action":"create_scene","scene":"levels/props.tscn","type":"Node3D","name":"Props"}""");
        await Step(_godot, """{"action":"add_node","scene":"levels/props.tscn","parent":"root","type":"MeshInstance3D","name":"Crate","properties":{"mesh":"BoxMesh"}}""");
        await Step(_godot, """{"action":"add_node","scene":"levels/props.tscn","parent":"Crate","type":"CollisionShape3D","name":"Shape","properties":{"shape":"BoxShape3D"}}""");
        var exported = await Step(_godot, """{"action":"export_mesh_library","scene":"levels/props.tscn","output":"levels/props.res"}""");
        Assert.Contains("Crate", exported);

        // --- game process -------------------------------------------------------------
        await Step(_godot, """{"action":"run","headless":true,"args":["--quit-after","30"]}""");
        await Task.Delay(4000);
        var output = await Step(_godot, """{"action":"output","tail":20}""");
        Assert.Contains("Godot Engine", output);
        await Step(_godot, """{"action":"stop"}""");

        // --- live editor bridge -------------------------------------------------------
        var installed = await Step(_editor, """{"action":"install"}""");
        Assert.Contains("bridge.json", installed + await File.ReadAllTextAsync(Path.Combine(_project, "addons", "sofia_bridge", "bridge.json")));
        Assert.Contains("sofia_bridge", await File.ReadAllTextAsync(Path.Combine(_project, "project.godot")));

        var (pid, launchError) = _engine.LaunchEditor("e2e", _project);
        Assert.Null(launchError);
        Assert.NotNull(pid);
        var connected = await WaitForSessionAsync(TimeSpan.FromSeconds(90));
        var diagnostics = _engine.EditorStatus(_project);
        Assert.True(connected, $"the editor never connected to the bridge (running={diagnostics.Running}, pid={diagnostics.Pid}):\n{diagnostics.Output}");

        await Step(_editor, """{"action":"status"}""");
        await Step(_editor, """{"action":"open_scene","scene":"scenes/main.tscn"}""");
        var liveTree = await Step(_editor, """{"action":"tree","depth":4}""");
        Assert.Contains("Main", liveTree);
        Assert.Contains("Player", liveTree);

        var liveAdd = await Step(_editor, """
            {"action":"add_node","parent":"root","type":"Area2D","name":"LiveZone","properties":{"position":"Vector2(120, 80)"}}
            """);
        Assert.Contains("LiveZone", liveAdd);
        await Step(_editor, """{"action":"set_property","node":"LiveZone","properties":{"monitoring":false}}""");
        Assert.Contains("Area2D", await Step(_editor, """{"action":"node","node":"LiveZone"}"""));
        await Step(_editor, """{"action":"select","node":"LiveZone"}""");
        await Step(_editor, """{"action":"save"}""");
        Assert.Contains("LiveZone", await File.ReadAllTextAsync(Path.Combine(_project, "scenes", "main.tscn")));

        await Step(_editor, """{"action":"play","mode":"current"}""");
        await Task.Delay(2500);
        await Step(_editor, """{"action":"stop_play"}""");
        await Step(_editor, """{"action":"delete_node","node":"LiveZone"}""");

        // Remaining live ops: duplicate, reload from disk, close.
        var duplicate = await Step(_editor, """{"action":"duplicate_node","node":"Player","name":"PlayerCopy"}""");
        Assert.Contains("PlayerCopy", duplicate);
        await Step(_editor, """{"action":"save"}""");
        Assert.Contains("PlayerCopy", await File.ReadAllTextAsync(Path.Combine(_project, "scenes", "main.tscn")));
        await Step(_editor, """{"action":"delete_node","node":"PlayerCopy"}""");
        await Step(_editor, """{"action":"reload"}""");
        await Step(_editor, """{"action":"close_scene"}""");
        Assert.Contains("Edited scene: (none)", await Step(_editor, """{"action":"scenes"}"""));

        // --- cleanup ------------------------------------------------------------------
        _engine.StopEditor(_project);
        await Task.Delay(1500);
        await Step(_editor, """{"action":"uninstall"}""");
        Assert.DoesNotContain("sofia_bridge", await File.ReadAllTextAsync(Path.Combine(_project, "project.godot")));
        Assert.False(Directory.Exists(Path.Combine(_project, "addons", "sofia_bridge")));
        Assert.Null(_bridge.Session(_project));
    }

    private async Task<bool> WaitForSessionAsync(TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (_bridge.Session(_project) is not null) return true;
            await Task.Delay(500);
        }
        return false;
    }

    /// <summary>Minimal valid RGBA PNG (stored deflate blocks) so the import pipeline has a real texture.</summary>
    private static byte[] Png(int width, int height, byte red, byte green, byte blue)
    {
        var raw = new List<byte>();
        for (var y = 0; y < height; y++)
        {
            raw.Add(0);
            for (var x = 0; x < width; x++) raw.AddRange([red, green, blue, 255]);
        }

        var zlib = new List<byte> { 0x78, 0x01 };
        var offset = 0;
        while (offset < raw.Count)
        {
            var size = Math.Min(65535, raw.Count - offset);
            var final = offset + size >= raw.Count;
            zlib.Add((byte)(final ? 1 : 0));
            zlib.Add((byte)(size & 0xFF));
            zlib.Add((byte)(size >> 8));
            zlib.Add((byte)(~size & 0xFF));
            zlib.Add((byte)((~size >> 8) & 0xFF));
            zlib.AddRange(raw.GetRange(offset, size));
            offset += size;
        }
        uint a = 1, b = 0;
        foreach (var value in raw)
        {
            a = (a + value) % 65521;
            b = (b + a) % 65521;
        }
        var adler = (b << 16) | a;
        zlib.AddRange([(byte)(adler >> 24), (byte)(adler >> 16), (byte)(adler >> 8), (byte)adler]);

        var png = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        void Chunk(string type, List<byte> data)
        {
            var payload = new List<byte>();
            foreach (var c in type) payload.Add((byte)c);
            payload.AddRange(data);
            var length = data.Count;
            png.AddRange([(byte)(length >> 24), (byte)(length >> 16), (byte)(length >> 8), (byte)length]);
            png.AddRange(payload);
            var crc = Crc32(payload);
            png.AddRange([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
        }

        var header = new List<byte>();
        header.AddRange([(byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width]);
        header.AddRange([(byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height]);
        header.AddRange([8, 6, 0, 0, 0]);
        Chunk("IHDR", header);
        Chunk("IDAT", zlib);
        Chunk("IEND", []);
        return png.ToArray();
    }

    private static uint Crc32(List<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return crc ^ 0xFFFFFFFFu;
    }
}
