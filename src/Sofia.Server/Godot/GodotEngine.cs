using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sofia.Server.Agent;
using Sofia.Server.Data;
using Sofia.Server.Domain;
using Sofia.Server.Events;
using Sofia.Server.Infrastructure;

namespace Sofia.Server.Godot;

public sealed record GodotVersion(string Raw, int Major, int Minor)
{
    public bool AtLeast(int major, int minor) => Major > major || (Major == major && Minor >= minor);
    public override string ToString() => Raw;
}

public sealed record GodotProjectInfo(
    string Path, string Name, string? MainScene, string? Renderer, int Scenes, int Scripts, int Resources, int Assets);

/// <summary>Outcome of one headless GDScript operation (see Godot/Scripts/godot_operations.gd).</summary>
public sealed record GodotOpResult(bool Ok, JsonObject? Data, string? Error, string Log)
{
    public static GodotOpResult Fail(string error, string log = "") => new(false, null, error, log);
}

public sealed record GodotRunInfo(
    string Project, string? Scene, bool Headless, int? Pid, string Status, int? ExitCode, DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt, int Lines);

/// <summary>
/// Owns everything that shells out to the Godot executable: discovery, version, project metadata, the bundled
/// headless operations script, and the long-running processes it starts (the game and the editor). One instance
/// per server; state is keyed by conversation so `godot stop`/deleting a conversation cleans up after itself.
/// </summary>
public sealed class GodotEngine(SofiaDb db, SofiaOptions options, ILogger<GodotEngine> log) : IHostedService
{
    private const int MaxLines = 2000;
    private const int MaxOutputChars = 400_000;
    private const string OperationScript = "Sofia.Server.Godot.Scripts.godot_operations.gd";
    private const int BridgePortFallback = 6515;

    private readonly object _gate = new();
    private readonly Dictionary<string, RunEntry> _runs = new();          // conversation id -> game process
    private readonly Dictionary<string, EditorEntry> _editors = new();    // normalized project path -> editor
    private readonly Dictionary<string, (GodotVersion Version, DateTimeOffset At)> _versions = new();
    private string? _scriptPath;

    private sealed class RunEntry
    {
        public required string SessionId { get; init; }
        public required string Project { get; init; }
        public string? Scene { get; init; }
        public required bool Headless { get; init; }
        public required Process Process { get; init; }
        public int? Pid { get; set; }
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? EndedAt { get; set; }
        public int? ExitCode { get; set; }
        public bool Killed { get; set; }
        public int Lines { get; set; }
        public int Chars { get; set; }
        public readonly StringBuilder Buffer = new();

        public void Append(string? line)
        {
            if (line is null) return;
            if (Buffer.Length > MaxOutputChars)
            {
                Buffer.Remove(0, Buffer.Length - MaxOutputChars / 2);
                Chars = Buffer.Length;
            }
            Buffer.Append(line).Append('\n');
            Lines++;
            Chars = Buffer.Length;
        }
    }

    private sealed class EditorEntry
    {
        public required string Project { get; init; }
        public required string? SessionId { get; init; }
        public required Process Process { get; init; }
        public int? Pid { get; set; }
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? EndedAt { get; set; }
        public int Lines { get; set; }
        public int Chars { get; set; }
        public readonly StringBuilder Buffer = new();

        public void Append(string? line)
        {
            if (line is null) return;
            if (Buffer.Length > MaxOutputChars)
            {
                Buffer.Remove(0, Buffer.Length - MaxOutputChars / 2);
                Chars = Buffer.Length;
            }
            Buffer.Append(line).Append('\n');
            Lines++;
            Chars = Buffer.Length;
        }
    }

    // ------------------------------------------------------------------ discovery

    public string? ConfiguredPath => db.GetConfig().GodotPath?.Trim();

    /// <summary>Configured path, then GODOT_PATH, then PATH and the usual install locations.</summary>
    public string? Resolve()
    {
        var configured = ConfiguredPath;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var resolved = ResolveExecutablePath(configured);
            if (resolved.Equals("godot", StringComparison.OrdinalIgnoreCase)) return ProcessRunner.FindOnPath("godot") ?? "godot";
            // A stale setting should not hide a working install, but it must be reported by VersionAsync.
            return resolved;
        }
        var fromEnv = Environment.GetEnvironmentVariable("GODOT_PATH");
        if (!string.IsNullOrWhiteSpace(fromEnv)) return ResolveExecutablePath(fromEnv);

        foreach (var name in new[] { "godot", "godot4", "Godot", "Godot_v4" })
        {
            var found = ProcessRunner.FindOnPath(name);
            if (found is not null) return found;
        }

        foreach (var candidate in PlatformCandidates())
            if (File.Exists(candidate)) return candidate;
        return null;
    }

    /// <summary>
    /// Accepts an executable or an install folder (people often point GODOT_PATH at the folder) and returns the
    /// executable to run; anything that cannot be resolved is returned unchanged so the error names what was configured.
    /// </summary>
    public static string ResolveExecutablePath(string path)
    {
        var trimmed = path.Trim().Trim('"');
        if (!Directory.Exists(trimmed)) return trimmed;

        var candidates = new List<string>();
        if (OperatingSystem.IsMacOS())
        {
            candidates.Add(Path.Combine(trimmed, "Godot.app", "Contents", "MacOS", "Godot"));
            candidates.Add(Path.Combine(trimmed, "Contents", "MacOS", "Godot"));
            candidates.Add(Path.Combine(trimmed, "Godot"));
        }
        foreach (var name in new[] { "godot.exe", "Godot.exe", "Godot", "godot", "godot4.exe", "godot4" })
            candidates.Add(Path.Combine(trimmed, name));
        try
        {
            candidates.AddRange(Directory.EnumerateFiles(trimmed, "Godot*.exe").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).Take(3));
        }
        catch (Exception)
        {
            // Unreadable folder: report the configured value as-is.
        }
        return candidates.FirstOrDefault(File.Exists) ?? trimmed;
    }

    private static IEnumerable<string> PlatformCandidates()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            yield return @"C:\Program Files\Godot\Godot.exe";
            yield return @"C:\Program Files\Godot\Godot_v4.exe";
            yield return @"C:\Program Files (x86)\Godot\Godot.exe";
            yield return Path.Combine(home, @"Godot\Godot.exe");
            yield return Path.Combine(home, @"scoop\apps\godot\current\Godot.exe");
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return "/Applications/Godot.app/Contents/MacOS/Godot";
            yield return Path.Combine(home, "Applications/Godot.app/Contents/MacOS/Godot");
        }
        else
        {
            yield return "/usr/bin/godot";
            yield return "/usr/local/bin/godot";
            yield return "/snap/bin/godot";
            yield return Path.Combine(home, ".local/bin/godot");
        }
    }

    /// <summary>The engine version, cached for five minutes. Null when the executable cannot be run.</summary>
    public async Task<(GodotVersion? Version, string? Error)> VersionAsync(CancellationToken ct)
    {
        var path = Resolve();
        if (path is null)
            return (null, "Godot was not found. Install Godot 4 or set its executable path in Settings (Godot engine path) "
                + "or the GODOT_PATH environment variable.");

        lock (_gate)
        {
            if (_versions.TryGetValue(path, out var cached) && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromMinutes(5))
                return (cached.Version, null);
        }

        if (!File.Exists(path) && !path.Equals("godot", StringComparison.OrdinalIgnoreCase))
            return (null, $"Godot executable not found at '{path}'. Update the Godot engine path in Settings.");

        try
        {
            var (exit, stdout, stderr) = await ProcessRunner.ExecAsync(path, ["--version"], null, ct, TimeSpan.FromSeconds(20));
            var raw = stdout.Trim();
            if (exit != 0 || raw.Length == 0)
                return (null, $"Could not read the Godot version from '{path}': {Text.FirstLine(stderr.Trim(), 300)}");
            var version = ParseVersion(raw);
            if (version is null) return (null, $"Unexpected Godot version output: {raw}");
            lock (_gate) _versions[path] = (version, DateTimeOffset.UtcNow);
            return (version, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, $"'{path} --version' timed out.");
        }
        catch (Exception ex)
        {
            return (null, $"Could not run '{path} --version': {ex.Message}");
        }
    }

    public static GodotVersion? ParseVersion(string raw)
    {
        var match = System.Text.RegularExpressions.Regex.Match(raw, @"(\d+)\.(\d+)");
        if (!match.Success) return null;
        return new GodotVersion(raw, int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value));
    }

    // ------------------------------------------------------------------ projects

    public static bool IsProject(string directory) => File.Exists(Path.Combine(directory, "project.godot"));

    /// <summary>Resolves an argument to a Godot project directory, walking up from the given folder.</summary>
    public static (string? Project, string? Error) ResolveProject(string? path, string cwd)
    {
        var start = path;
        if (string.IsNullOrWhiteSpace(start)) start = cwd;
        string full;
        try
        {
            full = Path.GetFullPath(Path.IsPathRooted(start) ? start : Path.Combine(cwd, start));
        }
        catch (Exception ex)
        {
            return (null, $"Invalid project path '{start}': {ex.Message}");
        }
        if (!Directory.Exists(full)) return (null, $"Directory does not exist: {full}");
        if (IsProject(full)) return (full, null);

        var current = new DirectoryInfo(full);
        for (var depth = 0; depth < 6 && current is not null; depth++)
        {
            if (IsProject(current.FullName)) return (current.FullName, null);
            current = current.Parent;
        }
        return (null, $"'{full}' is not a Godot project (no project.godot found in it or its parents). "
            + "Pass the project directory or use action 'list_projects' to find one.");
    }

    public List<(string Path, string Name)> ListProjects(string directory, bool recursive)
    {
        var found = new List<(string, string)>();
        string root;
        try { root = Path.GetFullPath(directory); } catch { return found; }
        if (!Directory.Exists(root)) return found;

        if (IsProject(root)) found.Add((root, Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar))));
        void Walk(string dir, int depth)
        {
            IEnumerable<string> children;
            try { children = Directory.EnumerateDirectories(dir); } catch { return; }
            foreach (var child in children)
            {
                var name = Path.GetFileName(child);
                if (name.StartsWith('.')) continue;
                if (name is "node_modules" or "bin" or "obj") continue;
                if (IsProject(child))
                {
                    if (!found.Any(p => PathsEqual(p.Item1, child))) found.Add((child, name));
                    continue; // do not descend into a project
                }
                if (recursive || depth == 0) Walk(child, depth + 1);
            }
        }
        Walk(root, 0);
        return found;
    }

    public GodotProjectInfo ProjectInfo(string project, GodotVersion? version)
    {
        var name = Path.GetFileName(project.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string? mainScene = null;
        string? renderer = null;
        try
        {
            foreach (var line in File.ReadLines(Path.Combine(project, "project.godot")))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("config/name=", StringComparison.Ordinal))
                    name = trimmed["config/name=".Length..].Trim().Trim('"');
                else if (trimmed.StartsWith("run/main_scene=", StringComparison.Ordinal))
                    mainScene = trimmed["run/main_scene=".Length..].Trim().Trim('"');
                else if (trimmed.StartsWith("renderer/rendering_method=", StringComparison.Ordinal))
                    renderer = trimmed["renderer/rendering_method=".Length..].Trim().Trim('"');
            }
        }
        catch (Exception ex)
        {
            log.LogDebug(ex, "Could not read project.godot in {Project}", project);
        }

        int scenes = 0, scripts = 0, resources = 0, assets = 0;
        static void Count(string dir, ref int scenes, ref int scripts, ref int resources, ref int assets)
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir); } catch { return; }
            foreach (var file in files)
            {
                var ext = Path.GetExtension(file).ToLowerInvariant();
                switch (ext)
                {
                    case ".tscn" or ".scn": scenes++; break;
                    case ".gd" or ".cs": scripts++; break;
                    case ".tres" or ".res": resources++; break;
                    case ".png" or ".jpg" or ".jpeg" or ".svg" or ".webp" or ".glb" or ".gltf" or ".obj" or ".wav" or ".ogg"
                        or ".mp3" or ".ttf" or ".otf" or ".gdshader" or ".shader" or ".anim" or ".escn": assets++; break;
                }
            }
            IEnumerable<string> dirs;
            try { dirs = Directory.EnumerateDirectories(dir); } catch { return; }
            foreach (var child in dirs)
            {
                var name = Path.GetFileName(child);
                if (name.StartsWith('.') || name is "node_modules" or "bin" or "obj") continue;
                Count(child, ref scenes, ref scripts, ref resources, ref assets);
            }
        }
        Count(project, ref scenes, ref scripts, ref resources, ref assets);
        return new GodotProjectInfo(project, name, mainScene, renderer, scenes, scripts, resources, assets) { };
    }

    // ------------------------------------------------------------------ headless operations

    /// <summary>Writes the embedded operations script and returns its path (rewritten when the content changes).</summary>
    public string EnsureOperationScript()
    {
        lock (_gate)
        {
            if (_scriptPath is not null && File.Exists(_scriptPath)) return _scriptPath;
            var dir = Path.Combine(options.DataDir, "godot", "scripts");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "godot_operations.gd");
            using var stream = typeof(GodotEngine).Assembly.GetManifestResourceStream(OperationScript)
                ?? throw new InvalidOperationException("The Godot operations script is missing from the assembly.");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var content = reader.ReadToEnd();
            if (!File.Exists(path) || File.ReadAllText(path) != content) File.WriteAllText(path, content);
            _scriptPath = path;
            return path;
        }
    }

    public async Task<GodotOpResult> RunOperationAsync(
        string project, string operation, JsonObject parameters, TimeSpan? timeout, CancellationToken ct)
    {
        var path = Resolve();
        if (path is null)
            return GodotOpResult.Fail("Godot was not found. Install Godot 4 or set its executable path in Settings.");

        var (version, versionError) = await VersionAsync(ct);
        if (version is null) return GodotOpResult.Fail(versionError ?? "Godot could not be started.");

        string script;
        try { script = EnsureOperationScript(); }
        catch (Exception ex) { return GodotOpResult.Fail($"Could not prepare the Godot operations script: {ex.Message}"); }

        var args = new List<string> { "--headless", "--path", project, "--script", script, operation, parameters.ToJsonString() };
        try
        {
            var (exit, stdout, stderr) = await ProcessRunner.ExecAsync(
                path, args, project, ct, timeout ?? TimeSpan.FromSeconds(120));
            return ParseOperationOutput(exit, stdout, stderr);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var seconds = (int)(timeout ?? TimeSpan.FromSeconds(120)).TotalSeconds;
            return GodotOpResult.Fail(
                $"Godot '{operation}' timed out after {seconds}s and was killed. A scene with a @tool script or a broken "
                + "import can hang the headless run; try opening the project once in the editor.");
        }
    }

    public static GodotOpResult ParseOperationOutput(int exit, string stdout, string stderr)
    {
        JsonObject? result = null;
        var log = new StringBuilder();
        foreach (var line in stdout.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed.StartsWith("__SOFIA__ ", StringComparison.Ordinal))
            {
                try { result = JsonNode.Parse(trimmed["__SOFIA__ ".Length..]) as JsonObject; }
                catch (JsonException) { /* keep the log */ }
                continue;
            }
            if (trimmed.Length > 0 && !trimmed.StartsWith("Godot Engine v", StringComparison.Ordinal))
                log.AppendLine(trimmed);
        }
        var diagnostics = stderr.Trim();
        if (diagnostics.Length > 0) log.AppendLine(diagnostics);

        var text = log.ToString().Trim();
        if (result is null)
        {
            var detail = text.Length > 0 ? Text.Truncate(text, 2000) : "no output";
            return GodotOpResult.Fail($"Godot exited with code {exit} without a result: {detail}", text);
        }
        var ok = result["ok"]?.GetValue<bool>() == true;
        if (!ok)
        {
            var error = result["error"]?.GetValue<string>() ?? "Godot reported a failure.";
            return GodotOpResult.Fail(error, text);
        }
        return new GodotOpResult(true, result["data"] as JsonObject ?? new JsonObject(), null, text);
    }

    // ------------------------------------------------------------------ game runs

    /// <summary>Starts the project in debug mode (never headless unless asked), replacing this conversation's run.</summary>
    public (GodotRunInfo? Run, string? Error) StartRun(string sessionId, string project, string? scene, bool headless, IEnumerable<string> extra)
    {
        var path = Resolve();
        if (path is null) return (null, "Godot was not found. Install Godot 4 or set its executable path in Settings.");

        RunEntry? previous;
        lock (_gate) _runs.TryGetValue(sessionId, out previous);
        if (previous is not null) KillRun(previous);

        var args = new List<string> { "-d", "--path", project };
        if (headless) args.Add("--headless");
        args.AddRange(extra);
        if (!string.IsNullOrWhiteSpace(scene)) args.Add(scene);

        var info = ProcessRunner.StartInfo(path, args, project);
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        var entry = new RunEntry { SessionId = sessionId, Project = project, Scene = scene, Headless = headless, Process = process };
        process.OutputDataReceived += (_, e) => entry.Append(e.Data);
        process.ErrorDataReceived += (_, e) => entry.Append(e.Data);
        process.Exited += (_, _) =>
        {
            lock (_gate)
            {
                entry.EndedAt ??= DateTimeOffset.UtcNow;
                try { entry.ExitCode ??= process.ExitCode; } catch { /* disposed */ }
            }
        };
        try
        {
            process.Start();
            entry.Pid = process.Id;
            process.StandardInput.Close();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            return (null, $"Could not start Godot: {ex.Message}");
        }

        lock (_gate) _runs[sessionId] = entry;
        return (ToInfo(entry), null);
    }

    public GodotRunInfo? StopRun(string sessionId)
    {
        RunEntry? entry;
        lock (_gate) _runs.TryGetValue(sessionId, out entry);
        if (entry is null) return null;
        KillRun(entry);
        return ToInfo(entry);
    }

    public GodotRunInfo? RunInfo(string sessionId)
    {
        lock (_gate) return _runs.TryGetValue(sessionId, out var entry) ? ToInfo(entry) : null;
    }

    /// <summary>Output of this conversation's run (kept after the game exits, unlike the MCP).</summary>
    public (GodotRunInfo? Run, string Output) RunOutput(string sessionId, int tail)
    {
        RunEntry? entry;
        lock (_gate) _runs.TryGetValue(sessionId, out entry);
        if (entry is null) return (null, "");
        string text;
        lock (_gate) text = entry.Buffer.ToString();
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return (ToInfo(entry), string.Join('\n', lines.TakeLast(Math.Max(1, tail))));
    }

    private void KillRun(RunEntry entry)
    {
        entry.Killed = true;
        try { ProcessRunner.Kill(entry.Process); } catch { /* gone */ }
        lock (_gate) entry.EndedAt ??= DateTimeOffset.UtcNow;
    }

    private static GodotRunInfo ToInfo(RunEntry entry)
    {
        bool running;
        try { running = entry.EndedAt is null && !entry.Process.HasExited; } catch { running = false; }
        var status = running ? "running" : entry.Killed ? "killed" : "exited";
        return new GodotRunInfo(entry.Project, entry.Scene, entry.Headless, entry.Pid, status, running ? null : entry.ExitCode,
            entry.StartedAt, entry.EndedAt, entry.Lines);
    }

    // ------------------------------------------------------------------ editors

    /// <summary>Launches the editor for a project and tracks the process so it can be stopped.</summary>
    public (int? Pid, string? Error) LaunchEditor(string? sessionId, string project)
    {
        var path = Resolve();
        if (path is null) return (null, "Godot was not found. Install Godot 4 or set its executable path in Settings.");

        EditorEntry? existing;
        lock (_gate) _editors.TryGetValue(Normalize(project), out existing);
        if (existing is not null && IsRunning(existing))
            return (existing.Pid, null);

        var info = ProcessRunner.StartInfo(path, ["-e", "--path", project], project);
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        var entry = new EditorEntry { Project = Normalize(project), SessionId = sessionId, Process = process };
        process.OutputDataReceived += (_, e) => entry.Append(e.Data);
        process.ErrorDataReceived += (_, e) => entry.Append(e.Data);
        process.Exited += (_, _) =>
        {
            lock (_gate) entry.EndedAt ??= DateTimeOffset.UtcNow;
        };
        try
        {
            process.Start();
            entry.Pid = process.Id;
            process.StandardInput.Close();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            return (null, $"Could not launch the Godot editor: {ex.Message}");
        }
        lock (_gate) _editors[Normalize(project)] = entry;
        return (entry.Pid, null);
    }

    public (bool Running, int? Pid, string Output) EditorStatus(string project)
    {
        EditorEntry? entry;
        lock (_gate) _editors.TryGetValue(Normalize(project), out entry);
        if (entry is null) return (false, null, "");
        var output = entry.Buffer.ToString();
        return (IsRunning(entry), entry.Pid, string.Join('\n', output.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(40)));
    }

    /// <summary>Every editor this server launched (running or not), for `godot editors`.</summary>
    public List<(string Project, int? Pid, bool Running, DateTimeOffset StartedAt, DateTimeOffset? EndedAt)> Editors()
    {
        lock (_gate)
            return _editors.Values
                .Select(e => (e.Project, e.Pid, IsRunning(e), e.StartedAt, e.EndedAt))
                .OrderBy(e => e.Project)
                .ToList();
    }

    public bool StopEditor(string project)
    {
        EditorEntry? entry;
        lock (_gate) _editors.TryGetValue(Normalize(project), out entry);
        if (entry is null) return false;
        try { ProcessRunner.Kill(entry.Process); } catch { /* gone */ }
        lock (_gate) entry.EndedAt ??= DateTimeOffset.UtcNow;
        return true;
    }

    private static bool IsRunning(EditorEntry entry)
    {
        try { return entry.EndedAt is null && !entry.Process.HasExited; } catch { return false; }
    }

    // ------------------------------------------------------------------ lifecycle

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        List<RunEntry> runs;
        List<EditorEntry> editors;
        lock (_gate)
        {
            runs = _runs.Values.ToList();
            editors = _editors.Values.ToList();
        }
        foreach (var run in runs)
        {
            log.LogInformation("Stopping Godot run for {Project}", run.Project);
            try { ProcessRunner.Kill(run.Process); } catch { /* gone */ }
        }
        foreach (var editor in editors.Where(IsRunning))
        {
            log.LogInformation("Stopping Godot editor for {Project}", editor.Project);
            try { ProcessRunner.Kill(editor.Process); } catch { /* gone */ }
        }
        return Task.CompletedTask;
    }

    /// <summary>Kills the game runs and editors a conversation started (used when it is deleted).</summary>
    public void KillSession(string sessionId)
    {
        List<RunEntry> runs;
        List<EditorEntry> editors;
        lock (_gate)
        {
            runs = _runs.Where(p => p.Value.SessionId == sessionId).Select(p => p.Value).ToList();
            editors = _editors.Where(p => p.Value.SessionId == sessionId).Select(p => p.Value).ToList();
            foreach (var key in _runs.Where(p => p.Value.SessionId == sessionId).Select(p => p.Key).ToList()) _runs.Remove(key);
        }
        foreach (var run in runs) KillRun(run);
        foreach (var editor in editors)
        {
            try { ProcessRunner.Kill(editor.Process); } catch { /* gone */ }
        }
    }

    public int BridgePort
    {
        get
        {
            var port = db.GetConfig().GodotBridgePort;
            return port is >= 1024 and <= 65535 ? port : BridgePortFallback;
        }
    }

    public static int DefaultBridgePort => BridgePortFallback;

    private static string Normalize(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool PathsEqual(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

/// <summary>Kills a conversation's Godot game runs and editors together with the conversation.</summary>
public sealed class GodotCleanupHandler(GodotEngine godot) : IEventHandler
{
    public Task HandleAsync(SofiaEvent e, CancellationToken ct)
    {
        if (e.Type == EventTypes.SessionDeleted && e.SessionId is not null) godot.KillSession(e.SessionId);
        return Task.CompletedTask;
    }
}
