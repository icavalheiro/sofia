using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sofia.Server.Data;
using Sofia.Server.Infrastructure;

namespace Sofia.Server.Godot;

/// <summary>The editor is not running, or the project's bridge addon is not installed/enabled.</summary>
public sealed class GodotBridgeNotConnectedException(string message) : Exception(message);

public sealed record GodotBridgeSessionInfo(
    string Project, string? Engine, string? Plugin, int? Pid, DateTimeOffset ConnectedAt);

public sealed record GodotBridgeResponse(bool Ok, JsonObject? Result, string? ErrorCode, string? Error);

/// <summary>
/// Loopback TCP endpoint the Godot editor plugin dials out to (see Godot/Bridge/plugin.gd). The plugin connects
/// with a per-project token, then Sofia sends newline-delimited JSON requests and reads one response per request id.
/// Binding here — instead of inside the user's project — keeps port ownership deterministic, supports several
/// editors at once and never exposes a listening socket from the game engine.
/// </summary>
public sealed class GodotBridge : IHostedService, IAsyncDisposable
{
    private const int Protocol = 1;
    private const int DefaultPort = 6515;

    private sealed class Connection
    {
        public required string Project { get; init; }
        public required TcpClient Client { get; init; }
        public required StreamReader Reader { get; init; }
        public required StreamWriter Writer { get; init; }
        public required SemaphoreSlim WriteLock { get; init; }
        public required ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> Pending { get; init; }
        public string? Engine { get; init; }
        public string? Plugin { get; init; }
        public int? Pid { get; init; }
        public DateTimeOffset ConnectedAt { get; } = DateTimeOffset.UtcNow;
    }

    private readonly SofiaDb _db;
    private readonly SofiaOptions _options;
    private readonly ILogger<GodotBridge> _log;
    private readonly ConcurrentDictionary<string, Connection> _connections = new();
    private readonly Dictionary<string, string> _tokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _tokenGate = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private int _nextId;
    private int _stopped;
    private string? _listenerError;

    public GodotBridge(SofiaDb db, SofiaOptions options, ILogger<GodotBridge> log)
    {
        _db = db;
        _options = options;
        _log = log;
        LoadTokens();
    }

    /// <summary>The port actually bound (config 0 means "pick a free port"; tests use that).</summary>
    public int ActualPort { get; private set; }

    public string? ListenerError => _listenerError;

    private string TokensPath => Path.Combine(_options.DataDir, "godot", "bridges.json");

    // ------------------------------------------------------------------ tokens

    private void LoadTokens()
    {
        try
        {
            if (!File.Exists(TokensPath)) return;
            if (JsonNode.Parse(File.ReadAllText(TokensPath)) is not JsonObject root) return;
            if (root["projects"] is not JsonObject projects) return;
            foreach (var (project, value) in projects)
                if (value?.GetValue<string>() is { Length: > 0 } token) _tokens[Normalize(project)] = token;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not read Godot bridge tokens from {Path}", TokensPath);
        }
    }

    private void SaveTokens()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(TokensPath)!);
            var projects = new JsonObject();
            lock (_tokenGate)
                foreach (var (project, token) in _tokens) projects[project] = token;
            var root = new JsonObject { ["projects"] = projects };
            File.WriteAllText(TokensPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not store Godot bridge tokens in {Path}", TokensPath);
        }
    }

    /// <summary>Token a project's addon must present in its hello message (created on first install).</summary>
    public string EnsureToken(string project)
    {
        var key = Normalize(project);
        lock (_tokenGate)
        {
            if (_tokens.TryGetValue(key, out var token)) return token;
            var generated = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            _tokens[key] = generated;
            SaveTokens();
            return generated;
        }
    }

    public string? TokenFor(string project)
    {
        lock (_tokenGate) return _tokens.GetValueOrDefault(Normalize(project));
    }

    public void ForgetToken(string project)
    {
        lock (_tokenGate)
        {
            if (!_tokens.Remove(Normalize(project))) return;
            SaveTokens();
        }
    }

    // ------------------------------------------------------------------ listener

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var configured = _db.GetConfig().GodotBridgePort;
        var port = configured is >= 0 and <= 65535 ? configured : DefaultPort;
        try
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            ActualPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _cts = new CancellationTokenSource();
            _acceptLoop = AcceptLoopAsync(_cts.Token);
            _log.LogInformation("Godot bridge listening on 127.0.0.1:{Port}", ActualPort);
        }
        catch (SocketException ex)
        {
            _listenerError = $"Could not listen on 127.0.0.1:{port} ({ex.SocketErrorCode}). Change the Godot bridge port in Settings.";
            _log.LogWarning(ex, "Godot bridge could not start on port {Port}", port);
            ActualPort = port;
        }
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // The host calls StopAsync and then disposes the singleton; both paths must be harmless.
        if (Interlocked.Exchange(ref _stopped, 1) == 1) return;
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { /* already stopped */ }
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop; } catch { /* shutting down */ }
        }
        foreach (var connection in _connections.Values) CloseConnection(connection, "server shutting down");
        _connections.Clear();
    }

    public ValueTask DisposeAsync() => new(StopAsync(CancellationToken.None));

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(ct); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            client.NoDelay = true;
            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        Connection? connection = null;
        try
        {
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 8192, leaveOpen: true);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), 8192, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };

            using var helloTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            helloTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            var helloLine = await reader.ReadLineAsync(helloTimeout.Token);
            if (helloLine is null) return;

            var hello = ParseObject(helloLine);
            if (hello is null || hello["t"]?.GetValue<string>() is not "hello")
            {
                await WriteAsync(writer, new JsonObject { ["t"] = "error", ["error"] = new JsonObject { ["code"] = "auth", ["message"] = "Expected a hello message." } });
                return;
            }
            if (hello["protocol"]?.GetValue<int>() != Protocol)
            {
                await WriteAsync(writer, new JsonObject
                {
                    ["t"] = "error",
                    ["error"] = new JsonObject { ["code"] = "protocol_mismatch", ["message"] = $"The addon speaks protocol {hello["protocol"]}, Sofia expects {Protocol}. Reinstall the bridge (godot_editor install)." },
                });
                return;
            }

            var project = Normalize(hello["project"]?.GetValue<string>() ?? "");
            var token = hello["token"]?.GetValue<string>() ?? "";
            var expected = TokenFor(project);
            if (string.IsNullOrEmpty(project) || expected is null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(token)))
            {
                _log.LogWarning("Godot bridge rejected a session for {Project} (unknown project or wrong token)", project);
                await WriteAsync(writer, new JsonObject
                {
                    ["t"] = "error",
                    ["error"] = new JsonObject { ["code"] = "auth", ["message"] = "Unknown project or invalid token. Reinstall the bridge from Sofia (godot_editor install)." },
                });
                return;
            }

            connection = new Connection
            {
                Project = project,
                Client = client,
                Reader = reader,
                Writer = writer,
                WriteLock = new SemaphoreSlim(1, 1),
                Pending = new ConcurrentDictionary<string, TaskCompletionSource<JsonObject>>(),
                Engine = hello["engine"]?.GetValue<string>(),
                Plugin = hello["plugin"]?.GetValue<string>(),
                Pid = hello["pid"] is JsonValue pid && pid.TryGetValue<int>(out var pidValue) ? pidValue : null,
            };

            if (_connections.TryRemove(project, out var previous)) CloseConnection(previous, "replaced by a newer editor session");
            _connections[project] = connection;
            _log.LogInformation("Godot bridge connected: {Project} ({Engine})", project, connection.Engine);
            await WriteAsync(writer, new JsonObject { ["t"] = "welcome", ["protocol"] = Protocol });

            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null) break;
                if (line.Length == 0) continue;
                var message = ParseObject(line);
                if (message is null) continue;
                if (message["t"]?.GetValue<string>() is "event") continue;
                var id = message["id"]?.ToJsonString().Trim('"');
                if (id is not null && connection.Pending.TryRemove(id, out var pending)) pending.TrySetResult(message);
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
        catch (IOException ex) { _log.LogDebug(ex, "Godot bridge connection dropped"); }
        catch (Exception ex) { _log.LogWarning(ex, "Godot bridge connection failed"); }
        finally
        {
            if (connection is not null)
            {
                if (_connections.TryGetValue(connection.Project, out var current) && ReferenceEquals(current, connection))
                    _connections.TryRemove(connection.Project, out _);
                CloseConnection(connection, "editor disconnected");
                _log.LogInformation("Godot bridge disconnected: {Project}", connection.Project);
            }
            try { client.Close(); } catch { /* gone */ }
        }
    }

    private static void CloseConnection(Connection connection, string reason)
    {
        foreach (var pending in connection.Pending.Values)
            pending.TrySetException(new GodotBridgeNotConnectedException($"The Godot editor disconnected ({reason})."));
        connection.Pending.Clear();
        try { connection.Client.Close(); } catch { /* gone */ }
    }

    private static async Task WriteAsync(StreamWriter writer, JsonObject message)
    {
        await writer.WriteLineAsync(message.ToJsonString());
    }

    private static JsonObject? ParseObject(string line)
    {
        try { return JsonNode.Parse(line) as JsonObject; }
        catch (JsonException) { return null; }
    }

    // ------------------------------------------------------------------ requests

    public GodotBridgeSessionInfo? Session(string project)
    {
        if (!_connections.TryGetValue(Normalize(project), out var connection)) return null;
        return new GodotBridgeSessionInfo(connection.Project, connection.Engine, connection.Plugin, connection.Pid, connection.ConnectedAt);
    }

    public IReadOnlyList<GodotBridgeSessionInfo> Sessions()
    {
        return _connections.Values
            .Select(c => new GodotBridgeSessionInfo(c.Project, c.Engine, c.Plugin, c.Pid, c.ConnectedAt))
            .OrderBy(c => c.Project)
            .ToList();
    }

    public async Task<GodotBridgeResponse> RequestAsync(
        string project, string op, JsonObject parameters, TimeSpan? timeout, CancellationToken ct)
    {
        var key = Normalize(project);
        if (!_connections.TryGetValue(key, out var connection))
            throw new GodotBridgeNotConnectedException(
                "No Godot editor is connected for this project. Open the project in the editor (godot launch_editor) and make "
                + "sure the sofia_bridge addon is installed and enabled (godot_editor install).");

        var id = Interlocked.Increment(ref _nextId).ToString();
        var message = new JsonObject { ["id"] = id, ["op"] = op, ["params"] = parameters.DeepClone() };
        var pending = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Pending[id] = pending;

        try
        {
            await connection.WriteLock.WaitAsync(ct);
            try { await WriteAsync(connection.Writer, message); }
            finally { connection.WriteLock.Release(); }

            var effective = timeout ?? TimeSpan.FromSeconds(30);
            var timeoutTask = Task.Delay(effective, ct);
            var completed = await Task.WhenAny(pending.Task, timeoutTask);
            if (completed != pending.Task)
            {
                ct.ThrowIfCancellationRequested();
                throw new TimeoutException($"The Godot editor did not answer '{op}' within {effective.TotalSeconds:0}s.");
            }
            var response = await pending.Task;
            var ok = response["ok"]?.GetValue<bool>() == true;
            var error = response["error"] as JsonObject;
            return new GodotBridgeResponse(
                ok,
                response["result"] as JsonObject,
                error?["code"]?.GetValue<string>(),
                error?["message"]?.GetValue<string>());
        }
        finally
        {
            connection.Pending.TryRemove(id, out _);
        }
    }

    private static string Normalize(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
