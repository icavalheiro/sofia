using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Sofia.Server.Data;
using Sofia.Server.Godot;
using Sofia.Server.Infrastructure;

namespace Sofia.Server.Tests;

/// <summary>Drives <see cref="GodotBridge"/> over a real loopback socket, playing the part of the editor addon.</summary>
public sealed class GodotBridgeTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sofia-godot-bridge", Guid.NewGuid().ToString("n"));
    private readonly List<TcpClient> _clients = [];
    private SofiaDb _db = null!;
    private GodotBridge _bridge = null!;
    private string _project = "";

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _project = Path.Combine(_root, "game");
        Directory.CreateDirectory(_project);
        File.WriteAllText(Path.Combine(_project, "project.godot"), "config_version=5\n");
        _db = new SofiaDb(Path.Combine(_root, "sofia.sqlite"));
        var config = _db.GetConfig();
        config.GodotBridgePort = 0;
        _db.SaveConfig(config);
        _bridge = new GodotBridge(_db, new SofiaOptions { DataDir = _root }, NullLogger<GodotBridge>.Instance);
        return _bridge.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        foreach (var client in _clients) client.Dispose();
        await ((IAsyncDisposable)_bridge).DisposeAsync();
        _db.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private sealed record Plugin(TcpClient Client, StreamReader Reader, StreamWriter Writer) : IDisposable
    {
        public void Dispose() => Client.Dispose();
    }

    private async Task<Plugin> ConnectAsync(string? token, string? project = null)
    {
        var client = new TcpClient();
        _clients.Add(client);
        await client.ConnectAsync(IPAddress.Loopback, _bridge.ActualPort);
        var stream = client.GetStream();
        var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        var reader = new StreamReader(stream, new UTF8Encoding(false));
        await writer.WriteLineAsync(new JsonObject
        {
            ["t"] = "hello",
            ["protocol"] = 1,
            ["token"] = token ?? "",
            ["project"] = project ?? _project,
            ["engine"] = "4.7.2.stable.mono",
            ["plugin"] = "0.1.0",
        }.ToJsonString());
        return new Plugin(client, reader, writer);
    }

    private static async Task<JsonObject> ReadAsync(StreamReader reader)
    {
        var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(line);
        return JsonNode.Parse(line!)!.AsObject();
    }

    [Fact]
    public async Task ListensOnAnEphemeralPortWhenConfiguredWithZero()
    {
        Assert.True(_bridge.ActualPort > 0);
        Assert.Null(_bridge.ListenerError);
        using var plugin = await ConnectAsync(_bridge.EnsureToken(_project));
        Assert.Equal("welcome", (await ReadAsync(plugin.Reader))["t"]!.GetValue<string>());
        var session = _bridge.Session(_project);
        Assert.NotNull(session);
        Assert.Equal("4.7.2.stable.mono", session!.Engine);
    }

    [Fact]
    public async Task RoundTripCarriesOneResponsePerRequestId()
    {
        using var plugin = await ConnectAsync(_bridge.EnsureToken(_project));
        Assert.Equal("welcome", (await ReadAsync(plugin.Reader))["t"]!.GetValue<string>());

        var request = _bridge.RequestAsync(_project, "scene.tree",
            new JsonObject { ["depth"] = 3 }, TimeSpan.FromSeconds(10), CancellationToken.None);

        var message = await ReadAsync(plugin.Reader);
        Assert.Equal("scene.tree", message["op"]!.GetValue<string>());
        Assert.Equal(3, message["params"]!["depth"]!.GetValue<int>());
        var id = message["id"]!.GetValue<string>();

        await plugin.Writer.WriteLineAsync(new JsonObject
        {
            ["id"] = id,
            ["ok"] = true,
            ["result"] = new JsonObject { ["nodes"] = 2, ["root"] = new JsonObject { ["name"] = "Main" } },
        }.ToJsonString());

        var response = await request;
        Assert.True(response.Ok);
        Assert.Equal(2, response.Result!["nodes"]!.GetValue<int>());
        Assert.Null(response.Error);
    }

    [Fact]
    public async Task StructuredErrorsReachTheCaller()
    {
        using var plugin = await ConnectAsync(_bridge.EnsureToken(_project));
        await ReadAsync(plugin.Reader);

        var request = _bridge.RequestAsync(_project, "scene.tree", new JsonObject(), TimeSpan.FromSeconds(10), CancellationToken.None);
        var message = await ReadAsync(plugin.Reader);
        await plugin.Writer.WriteLineAsync(new JsonObject
        {
            ["id"] = message["id"]!.GetValue<string>(),
            ["ok"] = false,
            ["error"] = new JsonObject { ["code"] = "no_scene", ["message"] = "No scene is open in the Godot editor." },
        }.ToJsonString());

        var response = await request;
        Assert.False(response.Ok);
        Assert.Equal("no_scene", response.ErrorCode);
        Assert.Contains("No scene", response.Error);
    }

    [Fact]
    public async Task WrongTokenIsRejectedAndNeverRegistersASession()
    {
        using var plugin = await ConnectAsync("not-the-token");
        var error = await ReadAsync(plugin.Reader);
        Assert.Equal("error", error["t"]!.GetValue<string>());
        Assert.Equal("auth", error["error"]!["code"]!.GetValue<string>());
        Assert.Null(_bridge.Session(_project));
    }

    [Fact]
    public async Task RequestsFailFastWhenNoEditorIsConnected()
    {
        await Assert.ThrowsAsync<GodotBridgeNotConnectedException>(() =>
            _bridge.RequestAsync(_project, "scene.tree", new JsonObject(), TimeSpan.FromSeconds(1), CancellationToken.None));
    }

    [Fact]
    public async Task SilentEditorTimesOut()
    {
        using var plugin = await ConnectAsync(_bridge.EnsureToken(_project));
        await ReadAsync(plugin.Reader);

        await Assert.ThrowsAsync<TimeoutException>(() =>
            _bridge.RequestAsync(_project, "scene.tree", new JsonObject(), TimeSpan.FromMilliseconds(300), CancellationToken.None));
        // The pending request is forgotten, so the next one still works.
        Assert.NotNull(_bridge.Session(_project));
    }

    [Fact]
    public async Task ASecondEditorForTheSameProjectReplacesTheFirst()
    {
        var token = _bridge.EnsureToken(_project);
        using var first = await ConnectAsync(token);
        await ReadAsync(first.Reader);
        using var second = await ConnectAsync(token);
        await ReadAsync(second.Reader);

        var session = _bridge.Session(_project);
        Assert.NotNull(session);
        var request = _bridge.RequestAsync(_project, "editor.status", new JsonObject(), TimeSpan.FromSeconds(10), CancellationToken.None);
        var message = await ReadAsync(second.Reader);
        await second.Writer.WriteLineAsync(new JsonObject
        {
            ["id"] = message["id"]!.GetValue<string>(),
            ["ok"] = true,
            ["result"] = new JsonObject { ["engine"] = "4.7.2.stable.mono" },
        }.ToJsonString());
        var response = await request;
        Assert.True(response.Ok);
    }
}
