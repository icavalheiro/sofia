using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Sofia.Server.Agent;
using Sofia.Server.Browser;
using Sofia.Server.Context;
using Sofia.Server.Data;
using Sofia.Server.Domain;
using Sofia.Server.Events;
using Sofia.Server.Infrastructure;
using Sofia.Server.Lsp;
using Sofia.Server.Mcp;
using Sofia.Server.Providers;
using Sofia.Server.Security;
using Sofia.Server.Vcs;

namespace Sofia.Server.Api;

public sealed record CreateProviderRequest(string Name, string? Type, string BaseUrl, string? ApiKey, List<string>? Models, string? PresetId);
public sealed record UpdateProviderRequest(bool? Enabled, string? ApiKey, string? BaseUrl, string? Name, bool? PreserveThinking = null, string? Icon = null);
public sealed record ProbeRequest(string? Type, string BaseUrl, string? ApiKey);
public sealed record CopilotPollRequest(string DeviceCode);
public sealed record SetModelEnabledRequest(string? Id, List<string>? Ids, bool Enabled);
public sealed record CreateMcpRequest(string Name, string? Transport, string? Command, string? Url, string? Token, Dictionary<string, string>? Env);
public sealed record CreateWorktreeRequest(string Directory, string Name);
public sealed record DeleteWorktreeRequest(string Directory, string Worktree, bool? Force);
public sealed record OpenRequest(string Path, string? App);
public sealed record PairConnectRequest(string Code);
/// <summary>Partial server-config update. Properties (not constructor parameters) so a partial JSON body binds by name.</summary>
public sealed record ConfigPatch
{
    public string? DefaultModel { get; init; }
    /// <summary>Vision model ('providerId/modelId') that describes images for chats whose model cannot see them; '' disables it.</summary>
    public string? ImageFallbackModel { get; init; }
    public string? Shell { get; init; }
    public bool? AutoCompact { get; init; }
    public double? CompactThreshold { get; init; }
    public bool? PruneToolResults { get; init; }
    public double? PruneThreshold { get; init; }
    public int? PruneKeepSteps { get; init; }
    public int? PruneMinChars { get; init; }
    /// <summary>Stop a run that repeats itself (same tool step without file changes, or repeating reasoning) and ask the user.</summary>
    public bool? LoopGuard { get; init; }
    /// <summary>Identical tool steps without a file change that trigger the loop card (2–10).</summary>
    public int? LoopToolRepeats { get; init; }
    /// <summary>Repetitions of one line or sentence inside a streamed reply that cut the stream (3–50).</summary>
    public int? LoopReasoningRepeats { get; init; }
    public bool? Discovery { get; init; }
    public int? MaxToolOutput { get; init; }
    public bool? KeepScreenAwake { get; init; }
    public bool? Knowledge { get; init; }
    public string? SearchProvider { get; init; }
    public string? SearxngUrl { get; init; }
    public bool? Sandbox { get; init; }
    public bool? SandboxNetwork { get; init; }
    /// <summary>'auto' | 'always' | 'never' — exposure of the `apply_patch` tool.</summary>
    public string? ApplyPatch { get; init; }
    /// <summary>Read-before-edit policy for edit/apply_patch/write-over-existing.</summary>
    public bool? ReadBeforeEdit { get; init; }
    /// <summary>'auto' or a browser catalog id (chrome, edge, brave, vivaldi, opera, chromium, firefox).</summary>
    public string? DefaultBrowser { get; init; }
    /// <summary>Godot executable path; '' auto-discovers (GODOT_PATH, PATH, usual install folders).</summary>
    public string? GodotPath { get; init; }
    /// <summary>Loopback port for the Godot editor bridge (0 = pick a free port at startup).</summary>
    public int? GodotBridgePort { get; init; }
    public LspConfigPatch? Lsp { get; init; }
    /// <summary>Editor bridge (live editor state) settings.</summary>
    public IdeConfigPatch? Ide { get; init; }
}

/// <summary>Partial update of the editor bridge settings.</summary>
public sealed record IdeConfigPatch(bool? Enabled, int? MaxSelectionChars);

/// <summary>Partial LSP config update; per-server entries merge with the stored ones.</summary>
public sealed record LspConfigPatch(bool? Enabled, bool? AutoDiagnostics, Dictionary<string, LspServerSettingPatch>? Servers);

public sealed record LspServerSettingPatch(bool? Enabled, string? Command);

public static class PlatformEndpoints
{
    public static void MapPlatformApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        // --- models and providers ----------------------------------------------

        api.MapGet("/models", (ProviderService providers) => Results.Ok(providers.Models()));
        api.MapPost("/models/enabled", (SetModelEnabledRequest body, ProviderService providers) =>
        {
            var ids = (body.Ids ?? []).Append(body.Id).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!).Distinct().ToList();
            if (ids.Count == 0) throw new ArgumentException("A model id is required.");
            providers.SetModelsEnabled(ids, body.Enabled);
            return Results.NoContent();
        });
        api.MapPost("/models/single-client", (SetModelEnabledRequest body, ProviderService providers) =>
        {
            var ids = (body.Ids ?? []).Append(body.Id).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!).Distinct().ToList();
            if (ids.Count == 0) throw new ArgumentException("A model id is required.");
            providers.SetSingleClient(ids, body.Enabled);
            return Results.NoContent();
        });
        api.MapGet("/providers", (ProviderService providers) => Results.Ok(providers.Providers()));
        api.MapGet("/providers/presets", () => Results.Ok(ProviderService.Presets.Select(p => new { p.Id, p.Name, p.Type, p.BaseUrl, p.EnvKey, p.Auth, p.Note })));

        // GitHub Copilot signs in with the OAuth device flow instead of a pasted key.
        api.MapPost("/providers/github-copilot/login", async (ProviderService providers, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await providers.Copilot.StartDeviceFlowAsync(ct));
            }
            catch (ProviderException ex)
            {
                throw new ArgumentException(ex.Message);
            }
        });

        api.MapPost("/providers/github-copilot/login/poll", async (CopilotPollRequest body, SofiaDb db, ProviderService providers, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.DeviceCode)) throw new ArgumentException("deviceCode is required.");
            DevicePoll poll;
            try
            {
                poll = await providers.Copilot.PollDeviceFlowAsync(body.DeviceCode, ct);
            }
            catch (ProviderException ex)
            {
                throw new ArgumentException(ex.Message);
            }
            if (poll.Status != "success") return Results.Ok(new { status = poll.Status, interval = poll.Interval, provider = (ProviderView?)null });

            var preset = ProviderService.Presets.First(p => p.Id == "github-copilot");
            var config = db.Providers.FindById(preset.Id) ?? new ProviderConfig
            {
                Id = preset.Id,
                Name = preset.Name,
                Type = preset.Type,
                Kind = "cloud",
                BaseUrl = preset.BaseUrl,
                ApiKeyEnv = preset.EnvKey,
                PresetId = preset.Id,
                Flavor = preset.Flavor,
                Custom = true,
            };
            config.ApiKey = poll.Token;
            config.Enabled = true;
            db.Providers.Upsert(config);
            await providers.RefreshAsync(discover: false, ct);
            return Results.Ok(new { status = "success", interval = (int?)null, provider = providers.Provider(preset.Id) });
        });

        api.MapPost("/providers", async (CreateProviderRequest body, SofiaDb db, ProviderService providers, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.BaseUrl)) throw new ArgumentException("Base URL is required.");
            var preset = ProviderService.Presets.FirstOrDefault(p => p.Id == body.PresetId);
            var type = body.Type is "anthropic" or "openai-responses" ? body.Type : preset?.Type ?? "openai";
            var id = preset is not null && db.Providers.FindById(preset.Id) is null ? preset.Id : Ids.New("prv");
            var config = new ProviderConfig
            {
                Id = id,
                Name = string.IsNullOrWhiteSpace(body.Name) ? preset?.Name ?? body.BaseUrl : body.Name.Trim(),
                Type = type,
                Kind = ProviderService.IsLoopback(body.BaseUrl) ? "local" : "cloud",
                BaseUrl = body.BaseUrl.Trim().TrimEnd('/'),
                ApiKey = string.IsNullOrWhiteSpace(body.ApiKey) ? null : body.ApiKey.Trim(),
                Custom = true,
                PresetId = preset?.Id,
                Flavor = preset?.Flavor ?? ProviderService.GuessFlavor(body.BaseUrl, type),
                Models = body.Models?.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()).Distinct().ToList() ?? [],
            };
            db.Providers.Insert(config);
            await providers.RefreshAsync(discover: false, ct);
            return Results.Ok(providers.Provider(config.Id));
        });

        api.MapPatch("/providers/{id}", async (string id, UpdateProviderRequest body, SofiaDb db, ProviderService providers, CancellationToken ct) =>
        {
            var config = db.Providers.FindById(id) ?? throw new NotFoundException("Provider not found.");
            if (body.Enabled is { } enabled) config.Enabled = enabled;
            if (body.ApiKey is { } key) config.ApiKey = string.IsNullOrWhiteSpace(key) ? null : key.Trim();
            if (!string.IsNullOrWhiteSpace(body.BaseUrl)) config.BaseUrl = body.BaseUrl.Trim().TrimEnd('/');
            if (!string.IsNullOrWhiteSpace(body.Name)) config.Name = body.Name.Trim();
            if (body.PreserveThinking is { } preserve) config.PreserveThinking = preserve;
            // An empty icon resets to the preset/runtime default; an absent field leaves the choice untouched.
            if (body.Icon is { } icon) config.Icon = string.IsNullOrWhiteSpace(icon) ? null : icon.Trim();
            db.Providers.Update(config);
            await providers.RefreshAsync(discover: false, ct);
            return Results.Ok(providers.Provider(id));
        });

        api.MapDelete("/providers/{id}", async (string id, SofiaDb db, ProviderService providers, CancellationToken ct) =>
        {
            var config = db.Providers.FindById(id) ?? throw new NotFoundException("Provider not found.");
            if (config.Discovered)
            {
                // Deleting a discovered runtime would bring it right back: disable it instead.
                config.Enabled = false;
                db.Providers.Update(config);
            }
            else
            {
                db.Providers.Delete(id);
            }
            await providers.RefreshAsync(discover: false, ct);
            return Results.NoContent();
        });

        api.MapPost("/providers/refresh", async (ProviderService providers, ModelCatalog catalog, SofiaDb db, CancellationToken ct) =>
        {
            // A manual refresh also updates the models.dev catalog; it runs off the request path because the
            // model list already has the last known limits.
            _ = catalog.EnsureFreshAsync();
            await providers.RefreshAsync(discover: true, ct);
            return Results.Ok(providers.Providers());
        });

        api.MapPost("/providers/probe", async (ProbeRequest body, ProviderService providers, CancellationToken ct) =>
        {
            try
            {
                var models = await providers.ProbeAsync(body.Type is "anthropic" or "openai-responses" ? body.Type : "openai", body.BaseUrl.Trim(), body.ApiKey, ct);
                return Results.Ok(new { models });
            }
            catch (Exception ex) when (ex is ProviderException or HttpRequestException or TaskCanceledException)
            {
                throw new ArgumentException($"Could not list models: {ex.Message}");
            }
        });

        // --- MCP ------------------------------------------------------------------

        api.MapGet("/mcp", (McpManager mcp) => Results.Ok(mcp.List()));

        api.MapPost("/mcp", async (CreateMcpRequest body, McpManager mcp, CancellationToken ct) =>
        {
            var transport = body.Transport == "web" ? "web" : "command";
            if (string.IsNullOrWhiteSpace(body.Name)) throw new ArgumentException("Name is required.");
            if (transport == "command" && string.IsNullOrWhiteSpace(body.Command)) throw new ArgumentException("Command is required.");
            if (transport == "web" && !Uri.TryCreate(body.Url, UriKind.Absolute, out _)) throw new ArgumentException("A valid URL is required.");
            var view = await mcp.AddAsync(new McpServerConfig
            {
                Name = body.Name.Trim(),
                Transport = transport,
                Command = body.Command?.Trim() ?? "",
                Url = body.Url?.Trim() ?? "",
                Token = string.IsNullOrWhiteSpace(body.Token) ? null : body.Token.Trim(),
                Env = body.Env ?? [],
            }, ct);
            return Results.Ok(view);
        });

        api.MapPost("/mcp/{id}/connect", async (string id, McpManager mcp, CancellationToken ct) =>
            Results.Ok(await mcp.ConnectAsync(id, ct) ?? throw new NotFoundException("MCP server not found.")));
        api.MapPost("/mcp/{id}/disconnect", async (string id, McpManager mcp) =>
            Results.Ok(await mcp.DisconnectAsync(id) ?? throw new NotFoundException("MCP server not found.")));
        api.MapDelete("/mcp/{id}", async (string id, McpManager mcp) =>
        {
            await mcp.RemoveAsync(id);
            return Results.NoContent();
        });

        // --- language servers (LSP) ----------------------------------------------------

        api.MapGet("/lsp", (LspManager lsp) => Results.Ok(lsp.ListViews()));
        api.MapPost("/lsp/{id}/restart", async (string id, LspManager lsp) =>
        {
            if (LspServerCatalog.Find(id) is null) throw new NotFoundException($"Language server '{id}' not found.");
            await lsp.RestartAsync(id);
            return Results.Ok(lsp.View(id));
        });
        api.MapPost("/lsp/{id}/install", async (string id, LspManager lsp, CancellationToken ct) =>
        {
            if (LspServerCatalog.Find(id) is null) throw new NotFoundException($"Language server '{id}' not found.");
            var (ok, output) = await lsp.InstallAsync(id, ct);
            return Results.Ok(new { ok, output, status = lsp.View(id)?.Status });
        });

        // --- agents, commands, skills ------------------------------------------------

        api.MapGet("/agents", (string? directory, AgentCatalog agents) => Results.Ok(agents.List(directory)
            .OrderBy(a => a.Source == "builtin" ? 0 : 1).ThenBy(a => a.Source == "builtin" ? "" : a.Id, StringComparer.OrdinalIgnoreCase)
            .Select(a => new { a.Id, a.Name, a.Description, a.Mode, a.Source, a.Path })));
        api.MapGet("/commands", (string? directory, CommandService commands) => Results.Ok(commands.List(directory)));
        api.MapGet("/skills", (string? directory, SkillService skills) => Results.Ok(skills.List(directory)));
        api.MapGet("/files", (string? directory) =>
        {
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return Results.Ok(Array.Empty<string>());
            var results = new List<string>();
            var stack = new Stack<string>();
            stack.Push(directory);
            while (stack.Count > 0 && results.Count < 2000)
            {
                var dir = stack.Pop();
                IEnumerable<string> files;
                IEnumerable<string> dirs;
                try
                {
                    files = Directory.EnumerateFiles(dir);
                    dirs = Directory.EnumerateDirectories(dir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                foreach (var f in files)
                {
                    if (results.Count >= 2000) break;
                    var rel = Path.GetRelativePath(directory, f).Replace('\\', '/');
                    if (!results.Contains(rel, StringComparer.Ordinal)) results.Add(rel);
                }
                foreach (var d in dirs)
                {
                    if (PathUtil.IgnoredDirs.Contains(Path.GetFileName(d))) continue;
                    // Skip hidden folders (dot-prefixed) to keep the list focused on project files.
                    if (Path.GetFileName(d).StartsWith('.')) continue;
                    stack.Push(d);
                }
            }
            results.Sort(StringComparer.OrdinalIgnoreCase);
            return Results.Ok(results);
        });

        // --- VCS ------------------------------------------------------------------------

        api.MapGet("/vcs", async (string? directory, GitService git, CancellationToken ct) =>
            Results.Ok(string.IsNullOrEmpty(directory) ? new VcsInfo(false, "", []) : await git.InfoAsync(directory, ct)));
        api.MapGet("/vcs/diff", async (string? directory, GitService git, CancellationToken ct) =>
            Results.Ok(string.IsNullOrEmpty(directory) ? [] : await git.DiffAsync(directory, ct)));

        api.MapGet("/worktrees", async (string? directory, GitService git, CancellationToken ct) =>
        {
            var info = string.IsNullOrEmpty(directory) ? null : await git.WorktreesAsync(directory, ct);
            return Results.Ok(new { root = info?.Root ?? "", worktrees = info?.Worktrees ?? [] });
        });
        api.MapPost("/worktrees", async (CreateWorktreeRequest body, GitService git, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await git.CreateWorktreeAsync(body.Directory, body.Name, ct));
            }
            catch (InvalidOperationException ex)
            {
                throw new ArgumentException(ex.Message);
            }
        });
        api.MapDelete("/worktrees", async ([FromBody] DeleteWorktreeRequest body, GitService git, CancellationToken ct) =>
        {
            try
            {
                await git.RemoveWorktreeAsync(body.Directory, body.Worktree, body.Force ?? false, ct);
                return Results.NoContent();
            }
            catch (InvalidOperationException ex)
            {
                throw new ArgumentException(ex.Message);
            }
        });

        // --- attachments -------------------------------------------------------------

        api.MapPost("/attachments", async (IFormFile file, SofiaDb db, SofiaOptions options, CancellationToken ct) =>
        {
            var id = Ids.New("att");
            var ext = Path.GetExtension(file.FileName);
            var storage = Path.Combine(options.AttachmentsDir, id + ext);
            await using (var stream = File.Create(storage)) await file.CopyToAsync(stream, ct);
            var mime = string.IsNullOrEmpty(file.ContentType) ? "application/octet-stream" : file.ContentType;
            var attachment = new Attachment
            {
                Id = id,
                Name = Path.GetFileName(file.FileName),
                Mime = mime,
                Kind = mime.StartsWith("image/") ? "image" : mime.StartsWith("video/") ? "video" : mime.StartsWith("audio/") ? "audio" : "file",
                Bytes = file.Length,
                Size = Text.HumanSize(file.Length),
                Url = $"/api/attachments/{id}",
                StoragePath = storage,
            };
            db.Attachments.Insert(attachment);
            return Results.Ok(attachment);
        }).DisableAntiforgery();

        api.MapGet("/attachments/{id}", (string id, SofiaDb db) =>
        {
            var attachment = db.Attachments.FindById(id) ?? throw new NotFoundException("Attachment not found.");
            if (!File.Exists(attachment.StoragePath)) throw new NotFoundException("Attachment file is missing.");
            return Results.File(attachment.StoragePath, attachment.Mime, attachment.Name, enableRangeProcessing: true);
        });

        // --- open in OS ----------------------------------------------------------------

        api.MapPost("/open", (OpenRequest body, HttpContext http) =>
        {
            if (!AccessMiddleware.IsLoopback(AccessMiddleware.ClientAddress(http))) return Results.Json(new { error = "Only available locally." }, statusCode: 403);
            if (string.IsNullOrWhiteSpace(body.Path) || body.Path.Contains('\0') || !Path.IsPathRooted(body.Path))
                throw new ArgumentException("An absolute path is required.");
            var target = Path.GetFullPath(body.Path);
            if (!Directory.Exists(target) && !File.Exists(target)) throw new ArgumentException($"Path not found: {target}");
            if (body.App == "terminal")
            {
                NativeTerminal.Open(target);
                return Results.NoContent();
            }
            // Arguments go through ArgumentList (no shell); VS Code on Windows is launched via its code.cmd shim, never `cmd /c`.
            var codeExe = body.App == "vscode" ? ProcessRunner.FindOnPath(OperatingSystem.IsWindows() ? "code.cmd" : "code") : null;
            if (body.App == "vscode" && codeExe is null) throw new ArgumentException("VS Code ('code') was not found on PATH.");
            var psi = body.App == "vscode" ? new ProcessStartInfo(codeExe!, ["--", target])
                : OperatingSystem.IsWindows() ? new ProcessStartInfo("explorer.exe", [target])
                : OperatingSystem.IsMacOS() ? new ProcessStartInfo("open", [target])
                : new ProcessStartInfo("xdg-open", [target]);            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            Process.Start(psi)?.Dispose();
            return Results.NoContent();
        });

        // --- config ----------------------------------------------------------------------

        api.MapGet("/config", (SofiaDb db, SofiaOptions options) => Results.Ok(ConfigView(db.GetConfig(), options)));

        api.MapPatch("/config", async (ConfigPatch body, SofiaDb db, SofiaOptions options, ProviderService providers, KeepAwakeService awake, Events.IEventBus bus, CancellationToken ct) =>
        {
            var config = db.GetConfig();
            var rediscover = false;
            if (body.DefaultModel is { } model) config.DefaultModel = model;
            if (body.ImageFallbackModel is { } fallback)
            {
                fallback = fallback.Trim();
                // An empty value switches the feature off; anything else has to be a real model that could see images.
                if (fallback.Length > 0)
                {
                    var resolvedFallback = providers.Resolve(fallback);
                    if (resolvedFallback is null || !resolvedFallback.Value.Model.CanSeeImages)
                        throw new ArgumentException("imageFallbackModel must be an available vision model ('providerId/modelId'), or '' to disable it.");
                }
                config.ImageFallbackModel = fallback;
            }
            if (body.Shell is { } shell) config.Shell = shell.Trim();
            if (body.AutoCompact is { } auto) config.AutoCompact = auto;
            if (body.CompactThreshold is { } threshold) config.CompactThreshold = Math.Clamp(threshold, 0.3, 0.98);
            if (body.PruneToolResults is { } pruneEnabled) config.PruneToolResults = pruneEnabled;
            // Pruning must trigger before compaction: clamp to a band that always stays below the compact threshold.
            var effectiveCompact = body.CompactThreshold is { } t ? Math.Clamp(t, 0.3, 0.98) : config.CompactThreshold;
            if (body.PruneThreshold is { } pruneThreshold) config.PruneThreshold = Math.Clamp(pruneThreshold, 0.2, effectiveCompact - 0.05);
            if (body.PruneKeepSteps is { } keepSteps) config.PruneKeepSteps = Math.Clamp(keepSteps, 1, 50);
            if (body.PruneMinChars is { } minChars) config.PruneMinChars = Math.Clamp(minChars, 200, 100_000);
            if (body.LoopGuard is { } loopGuard) config.LoopGuard = loopGuard;
            if (body.LoopToolRepeats is { } loopTools) config.LoopToolRepeats = Math.Clamp(loopTools, 2, 10);
            if (body.LoopReasoningRepeats is { } loopReasoning) config.LoopReasoningRepeats = Math.Clamp(loopReasoning, 3, 50);
            // A compact threshold that drops below the pruning one invalidates the band: keep the invariant.
            if (config.PruneThreshold > effectiveCompact - 0.05) config.PruneThreshold = Math.Max(0.2, effectiveCompact - 0.05);
            if (body.Discovery is { } discovery)
            {
                rediscover = discovery && !config.Discovery;
                config.Discovery = discovery;
            }
            if (body.MaxToolOutput is { } max) config.MaxToolOutput = Math.Clamp(max, 2_000, 1_000_000);
            if (body.KeepScreenAwake is { } awakeSetting) config.KeepScreenAwake = awakeSetting;
            if (body.Knowledge is { } knowledge) config.Knowledge = knowledge;
            if (body.SearchProvider is { } searchProvider)
            {
                if (searchProvider is not ("duckduckgo" or "searxng")) throw new ArgumentException("searchProvider must be 'duckduckgo' or 'searxng'.");
                config.SearchProvider = searchProvider;
            }
            if (body.SearxngUrl is { } searxng)
            {
                searxng = searxng.Trim();
                if (searxng.Length > 0 && !(Uri.TryCreate(searxng, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"))
                    throw new ArgumentException("searxngUrl must be an absolute http(s) URL.");
                config.SearxngUrl = searxng;
            }
            if (body.Sandbox is { } sandboxSetting) config.Sandbox = sandboxSetting;
            if (body.SandboxNetwork is { } sandboxNetwork) config.SandboxNetwork = sandboxNetwork;
            if (body.ApplyPatch is { } applyPatch)
            {
                if (applyPatch is not ("auto" or "always" or "never")) throw new ArgumentException("applyPatch must be 'auto', 'always' or 'never'.");
                config.ApplyPatch = applyPatch;
            }
            if (body.ReadBeforeEdit is { } readBeforeEdit) config.ReadBeforeEdit = readBeforeEdit;
            if (body.DefaultBrowser is { } defaultBrowser)
            {
                var browser = defaultBrowser.Trim().ToLowerInvariant();
                if (browser != BrowserCatalog.Auto && !BrowserCatalog.IsKnown(browser))
                    throw new ArgumentException($"defaultBrowser must be 'auto' or one of: {string.Join(", ", BrowserCatalog.Ids)}.");
                config.DefaultBrowser = browser;
            }
            if (body.GodotPath is { } godotPath)
            {
                var trimmed = godotPath.Trim().Trim('"');
                if (trimmed.Length > 0 && trimmed != "godot" && !File.Exists(trimmed))
                    throw new ArgumentException($"Godot executable not found: {trimmed}");
                config.GodotPath = trimmed;
            }
            if (body.GodotBridgePort is { } godotPort)
            {
                if (godotPort is < 0 or > 65535) throw new ArgumentException("godotBridgePort must be between 0 and 65535 (0 = automatic).");
                config.GodotBridgePort = godotPort;
            }
            if (body.Lsp is { } lspPatch)
            {
                if (lspPatch.Enabled is { } lspEnabled) config.Lsp.Enabled = lspEnabled;
                if (lspPatch.AutoDiagnostics is { } lspAuto) config.Lsp.AutoDiagnostics = lspAuto;
                if (lspPatch.Servers is not null)
                    foreach (var (id, server) in lspPatch.Servers)
                    {
                        var setting = config.Lsp.Servers.TryGetValue(id, out var existing) && existing is not null
                            ? existing
                            : config.Lsp.Servers[id] = new LspServerSetting();
                        if (server.Enabled is { } sEnabled) setting.Enabled = sEnabled;
                        if (server.Command is { } command) setting.Command = string.IsNullOrWhiteSpace(command) ? null : command.Trim();
                    }
            }
            if (body.Ide is { } idePatch)
            {
                config.Ide ??= new Ide.IdeConfig();
                if (idePatch.Enabled is { } ideEnabled) config.Ide.Enabled = ideEnabled;
                if (idePatch.MaxSelectionChars is { } ideMax) config.Ide.MaxSelectionChars = Math.Clamp(ideMax, 200, 200_000);
            }
            db.SaveConfig(config);
            awake.Refresh();
            // Settings changed from a client: let every other client refresh what depends on them (the editor bridge
            // chips disappear at once when it is switched off, LSP panels reload, …).
            bus.Publish(Events.EventTypes.ConfigChanged, new { scope = "global", directory = "" });
            if (rediscover) await providers.RefreshAsync(discover: true, ct);
            return Results.Ok(ConfigView(config, options));
        });

        // --- knowledge notes ---------------------------------------------------------------

        api.MapGet("/knowledge", (string? workspaceId, string? agent, KnowledgeService knowledge) =>
            Results.Ok(knowledge.List(workspaceId, agent)));

        api.MapDelete("/knowledge/{id}", (string id, KnowledgeService knowledge) =>
            knowledge.Delete(id) ? Results.NoContent() : throw new NotFoundException("Knowledge note not found."));

        // --- pairing ----------------------------------------------------------------------

        api.MapPost("/pair", (HttpContext http, PairingService pairing) =>
        {
            if (!AccessMiddleware.IsLoopback(AccessMiddleware.ClientAddress(http))) return Results.Json(new { error = "Pairing codes can only be created locally." }, statusCode: 403);
            var (code, expiresIn) = pairing.CreateCode();
            return Results.Ok(new { code, expiresIn });
        });

        api.MapPost("/pair/connect", (PairConnectRequest body, PairingService pairing) =>
        {
            var token = pairing.Redeem(body.Code ?? "");
            return token is null
                ? Results.Json(new { error = "Invalid or expired pairing code." }, statusCode: 401)
                : Results.Ok(new { token });
        });
    }

    private static object ConfigView(ServerConfig c, SofiaOptions options)
    {
        var status = SandboxFactory.Create().Status;
        return new
        {
            c.DefaultModel,
            c.ImageFallbackModel,
            c.Shell,
            c.AutoCompact,
            c.CompactThreshold,
            c.PruneToolResults,
            c.PruneThreshold,
            c.PruneKeepSteps,
            c.PruneMinChars,
            c.LoopGuard,
            c.LoopToolRepeats,
            c.LoopReasoningRepeats,
            c.Discovery,
            c.MaxToolOutput,
            c.KeepScreenAwake,
            c.Knowledge,
            c.SearchProvider,
            c.SearxngUrl,
            c.Sandbox,
            c.SandboxNetwork,
            c.ApplyPatch,
            c.ReadBeforeEdit,
            c.DefaultBrowser,
            c.GodotPath,
            c.GodotBridgePort,
            lsp = new { c.Lsp.Enabled, c.Lsp.AutoDiagnostics, c.Lsp.Servers },
            ide = new { enabled = c.Ide?.Enabled ?? true, maxSelectionChars = c.Ide?.MaxSelectionChars ?? 20_000 },
            sandboxStatus = new { available = status.Available, backend = status.Backend, reason = status.Reason },
            dataDir = options.DataDir,
            configPath = options.DbPath,
        };
    }
}
