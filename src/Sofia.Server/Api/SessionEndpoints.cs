using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Sofia.Server.Agent;
using Sofia.Server.Changes;
using Sofia.Server.Context;
using Sofia.Server.Data;
using Sofia.Server.Domain;
using Sofia.Server.Infrastructure;
using Sofia.Server.Mcp;
using Sofia.Server.Providers;
using Sofia.Server.Security;
using Sofia.Server.Vcs;

namespace Sofia.Server.Api;

public sealed record CreateWorkspaceRequest(string? Kind, string? Path, string? Name, string? Icon, string? ModelId);
public sealed record UpdateWorkspaceRequest(string? Name, string? Icon, string? ModelId, bool? Expanded, int? Order, bool? Sandbox = null);
public sealed record CreateSessionRequest(string? Title, string? Origin = null);
public sealed record ReorderRequest(List<string>? Ids);
public sealed record UpdateSessionRequest(string? Title, string? ModelId, string? Agent, string? PermissionMode, string? ReasoningMode, bool? Sandbox = null);
public sealed record CommandRequest(string Name, string? Arguments, List<string>? Attachments = null);
public sealed record RevertRequest(string MessageId);
public sealed record PermissionReplyRequest(string Decision);
/// <summary>Answer to a question card: one value per question plus an optional "anything else you want to add?" note.</summary>
public sealed class AnswerRequest
{
    public List<JsonElement?>? Answers { get; set; }
    public string? Extra { get; set; }
}
public sealed record SkillRequest(string SkillId);
public sealed record SessionMcpRequest(string? Name, string? Transport, string? Command, List<string>? Args, string? Url, string? Token, Dictionary<string, string>? Env);
public sealed record ImportRequest(string? WorkspaceId, Session Info, List<Message>? Messages);

public static class SessionEndpoints
{
    public static string Version => ProviderIdentity.Version;

    public static void MapSessionApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/health", () => Results.Ok(new { status = "ok", name = "sofia", version = Version }));

        api.MapGet("/server", (IServer server, SofiaOptions options) =>
        {
            var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses.ToList() ?? [];
            var urls = new List<string>();
            var reachable = false;
            foreach (var address in addresses)
            {
                var wildcard = address.Contains("0.0.0.0") || address.Contains("[::]") || address.Contains("+") || address.Contains("*");
                var uri = new Uri(address.Replace("+", "localhost").Replace("*", "localhost").Replace("[::]", "localhost").Replace("0.0.0.0", "localhost"));
                var loopback = !wildcard && (uri.IsLoopback || uri.Host == "localhost");
                if (!loopback) reachable = true;
                // Always advertise the machine's network addresses, never the loopback one.
                if (wildcard || loopback) urls.AddRange(LocalAddresses().Select(ip => $"http://{ip}:{uri.Port}"));
                else urls.Add(address);
            }
            if (urls.Count == 0) urls.AddRange(addresses);
            return Results.Ok(new { version = Version, urls = urls.Distinct().ToList(), dataDir = options.DataDir, remoteAuth = reachable, networkReachable = reachable });
        });

        // --- workspaces ---------------------------------------------------------

        api.MapGet("/workspaces", (SessionStore store) => Results.Ok(store.Workspaces()));

        api.MapPost("/workspaces", (CreateWorkspaceRequest body, SofiaDb db, SessionStore store) =>
        {
            var kind = body.Kind == "chat" ? "chat" : "folder";
            var path = "";
            if (kind == "folder")
            {
                if (string.IsNullOrWhiteSpace(body.Path)) throw new ArgumentException("A folder workspace needs a path.");
                path = PathUtil.Normalize(body.Path.Trim().Trim('"'));
                if (!Directory.Exists(path)) throw new ArgumentException($"Folder not found: {path}");
                var existing = db.Workspaces.FindAll().FirstOrDefault(w => w.Kind == "folder" && PathUtil.Same(w.Path, path));
                if (existing is not null)
                {
                    return Results.Ok(WorkspaceView.From(existing, db.Sessions.Find(s => s.WorkspaceId == existing.Id).OrderByDescending(s => s.UpdatedAt).ToList()));
                }
            }
            var all = db.Workspaces.FindAll().ToList();
            var workspace = new Workspace
            {
                Id = Ids.New("ws"),
                Kind = kind,
                Path = path,
                Name = !string.IsNullOrWhiteSpace(body.Name) ? body.Name.Trim() : kind == "folder" ? System.IO.Path.GetFileName(path) is { Length: > 0 } n ? n : path : "New group",
                Icon = body.Icon ?? (kind == "chat" ? "chat" : "folder"),
                ModelId = body.ModelId ?? "",
                Expanded = true,
                Order = all.Count == 0 ? 0 : kind == "folder" ? all.Min(w => w.Order) - 1 : all.Max(w => w.Order) + 1,
            };
            db.Workspaces.Insert(workspace);
            store.PublishWorkspace(workspace);
            var session = store.CreateSession(workspace);
            return Results.Ok(WorkspaceView.From(workspace, [session]));
        });

        api.MapPatch("/workspaces/{id}", (string id, UpdateWorkspaceRequest body, SofiaDb db, SessionStore store) =>
        {
            var workspace = db.Workspaces.FindById(id) ?? throw new NotFoundException("Workspace not found.");
            if (body.Name is { } name && name.Trim().Length > 0) workspace.Name = name.Trim();
            if (body.Icon is { } icon) workspace.Icon = icon;
            if (body.ModelId is { } model) workspace.ModelId = model;
            if (body.Expanded is { } expanded) workspace.Expanded = expanded;
            if (body.Order is { } order) workspace.Order = order;
            if (body.Sandbox is { } sandbox) workspace.Sandbox = sandbox;
            db.Workspaces.Update(workspace);
            store.PublishWorkspace(workspace);
            return Results.Ok(WorkspaceView.From(workspace, null));
        });

        api.MapDelete("/workspaces/{id}", (string id, SofiaDb db, SessionStore store, AgentService agents, Events.IEventBus bus) =>
        {
            var workspace = db.Workspaces.FindById(id) ?? throw new NotFoundException("Workspace not found.");
            foreach (var session in db.Sessions.Find(s => s.WorkspaceId == id).ToList())
            {
                agents.Abort(session.Id);
                db.DeleteSession(session.Id);
            }
            db.Workspaces.Delete(id);
            db.Knowledge.DeleteMany(k => k.Scope == KnowledgeScope.Workspace && k.WorkspaceId == id);
            db.DeleteWorkspaceMemory(id);
            db.DeleteWorkspaceTasks(id);
            db.Compact();
            bus.Publish(Events.EventTypes.WorkspaceDeleted, new { id }, workspaceId: id);
            return Results.NoContent();
        });

        api.MapPost("/workspaces/{id}/sessions", (string id, CreateSessionRequest? body, SofiaDb db, SessionStore store) =>
        {
            var workspace = db.Workspaces.FindById(id) ?? throw new NotFoundException("Workspace not found.");
            // Modes still come from the workspace's most recent chat; the model does not: a new chat starts on the
            // workspace's base model (see SessionStore.CreateSession).
            var template = db.Sessions.Find(s => s.WorkspaceId == id && s.ParentId == null).OrderByDescending(s => s.UpdatedAt).FirstOrDefault();
            return Results.Ok(store.CreateSession(workspace, body?.Title, template, workspaceModelFirst: true, origin: body?.Origin));
        });

        api.MapPut("/workspaces/order", (ReorderRequest body, SessionStore store) =>
        {
            store.ReorderWorkspaces(body.Ids ?? []);
            return Results.NoContent();
        });

        api.MapPut("/workspaces/{id}/sessions/order", (string id, ReorderRequest body, SofiaDb db, SessionStore store) =>
        {
            _ = db.Workspaces.FindById(id) ?? throw new NotFoundException("Workspace not found.");
            store.Reorder(id, body.Ids ?? []);
            return Results.NoContent();
        });

        // --- sessions -----------------------------------------------------------

        api.MapGet("/sessions/status", (AgentService agents) => Results.Ok(agents.Statuses()));

        api.MapGet("/sessions/{id}", (string id, AgentService agents, SofiaDb db) =>
        {
            var (session, _) = agents.Load(id);
            return Results.Ok(WithMessages(session, db.SessionMessages(id)));
        });

        api.MapPatch("/sessions/{id}", (string id, UpdateSessionRequest body, AgentService agents) =>
        {
            var (session, _) = agents.Load(id);
            return Results.Ok(agents.ApplySettings(session, body.ModelId, body.Agent, body.PermissionMode, body.ReasoningMode, body.Title, body.Sandbox));
        });

        api.MapDelete("/sessions/{id}", async (string id, AgentService agents, SessionStore store, McpManager mcp) =>
        {
            var (session, _) = agents.Load(id);
            agents.Abort(id);
            await mcp.RemoveSessionAsync(id);
            store.DeleteSession(session);
            return Results.NoContent();
        });

        // Parking a conversation in its workspace's "Archived" folder. A live run is stopped
        // first so nothing keeps writing into a conversation the user put away.
        api.MapPost("/sessions/{id}/archive", (string id, AgentService agents, SessionStore store) =>
        {
            var (session, _) = agents.Load(id);
            agents.Abort(id);
            store.SetArchived(session, true);
            return Results.Ok(session);
        });

        api.MapPost("/sessions/{id}/unarchive", (string id, AgentService agents, SessionStore store) =>
        {
            var (session, _) = agents.Load(id);
            store.SetArchived(session, false);
            return Results.Ok(session);
        });

        api.MapPost("/sessions/{id}/pin", (string id, AgentService agents, SessionStore store) =>
        {
            var (session, _) = agents.Load(id);
            store.SetPinned(session, true);
            return Results.Ok(session);
        });

        api.MapPost("/sessions/{id}/unpin", (string id, AgentService agents, SessionStore store) =>
        {
            var (session, _) = agents.Load(id);
            store.SetPinned(session, false);
            return Results.Ok(session);
        });

        api.MapPost("/sessions/{id}/prompt", (string id, PromptInput body, AgentService agents) =>
            Results.Ok(new { messageId = agents.Prompt(id, body) }));

        api.MapPost("/sessions/{id}/command", async (string id, CommandRequest body, AgentService agents, CancellationToken ct) =>
            Results.Ok(new { messageId = await agents.CommandAsync(id, body.Name.TrimStart('/'), body.Arguments, body.Attachments, ct) }));

        api.MapPost("/sessions/{id}/abort", (string id, AgentService agents) =>
        {
            agents.Abort(id);
            return Results.NoContent();
        });

        api.MapDelete("/sessions/{id}/queued/{messageId}", (string id, string messageId, AgentService agents) =>
        {
            agents.RemoveQueuedMessage(id, messageId);
            return Results.NoContent();
        });

        api.MapPost("/sessions/{id}/compact", (string id, AgentService agents) =>
        {
            agents.Compact(id);
            return Results.NoContent();
        });

        api.MapPost("/sessions/{id}/continue", (string id, AgentService agents) =>
            Results.Ok(new { messageId = agents.Continue(id) }));

        api.MapPost("/sessions/{id}/retry", (string id, RevertRequest body, AgentService agents) =>
            Results.Ok(new { messageId = agents.Retry(id, body.MessageId) }));

        api.MapPost("/sessions/{id}/revert", (string id, RevertRequest body, AgentService agents) =>
        {
            var (removed, restored) = agents.Revert(id, body.MessageId);
            return Results.Ok(new { removed, restoredFiles = restored });
        });

        api.MapPost("/sessions/{id}/branch", (string id, RevertRequest body, AgentService agents, SofiaDb db) =>
        {
            var branch = agents.Branch(id, body.MessageId);
            return Results.Ok(WithMessages(branch, db.SessionMessages(branch.Id)));
        });

        api.MapPost("/sessions/{id}/permissions/{requestId}", (string id, string requestId, PermissionReplyRequest body, AgentService agents) =>
        {
            agents.ReplyPermission(id, requestId, body.Decision);
            return Results.NoContent();
        });

        api.MapPost("/sessions/{id}/questions/{formId}", (string id, string formId, AnswerRequest body, AgentService agents) =>
        {
            agents.Answer(id, formId, body.Answers ?? [], body.Extra);
            return Results.NoContent();
        });

        api.MapGet("/sessions/{id}/diff", async (string id, AgentService agents, ChangeTracker changes, GitService git, SofiaDb db, CancellationToken ct) =>
        {
            var (_, workspace) = agents.Load(id);
            var ids = new List<string> { id };
            ids.AddRange(Descendants(db, id));
            // The workspace root: the folder, or the user's home folder for a chat (edits there show home-relative).
            var root = workspace.Root;
            var diffs = ids.SelectMany(sid => changes.SessionDiff(sid, root))
                .GroupBy(d => d.File).Select(g => g.Last()).ToList();
            // Files Git ignores are not workspace changes — the panel lists what a commit could carry. Snapshots are
            // kept, so reverting a message still restores those files. A chat has no folder, so git is never asked.
            var paths = diffs.Select(d => Absolute(root, d.File)).ToList();
            var ignored = await git.IgnoredAsync(workspace.Path, paths, ct);
            return Results.Ok(diffs.Where((_, index) => !ignored.Contains(paths[index])).ToList());
        });

        api.MapPost("/sessions/{id}/skills", (string id, SkillRequest body, AgentService agents, SessionStore store) =>
        {
            var (session, _) = agents.Load(id);
            if (!session.ActiveSkills.Contains(body.SkillId)) session.ActiveSkills.Add(body.SkillId);
            store.SaveSession(session);
            return Results.Ok(session);
        });

        api.MapDelete("/sessions/{id}/skills/{skillId}", (string id, string skillId, AgentService agents, SessionStore store) =>
        {
            var (session, _) = agents.Load(id);
            session.ActiveSkills.Remove(skillId);
            store.SaveSession(session);
            return Results.Ok(session);
        });

        api.MapGet("/sessions/{id}/tasks", (string id, SofiaDb db) =>
            Results.Ok(db.Tasks.Find(t => t.SessionId == id).OrderBy(t => t.Order).ThenBy(t => t.CreatedAt).ToList()));

        api.MapDelete("/sessions/{id}/tasks", (string id, SofiaDb db, AgentService agents, Events.IEventBus bus) =>
        {
            var (session, workspace) = agents.Load(id);
            db.Tasks.DeleteMany(t => t.SessionId == id);
            var remaining = db.Tasks.Find(t => t.SessionId == id).OrderBy(t => t.Order).ThenBy(t => t.CreatedAt)
                .Select(t => new { id = t.Id, title = t.Title, status = t.Status, createdAt = t.CreatedAt, updatedAt = t.UpdatedAt })
                .ToList();
            bus.Publish(Events.EventTypes.TasksUpdated, new { sessionId = id, tasks = remaining }, id, workspace.Id);
            return Results.NoContent();
        });

        // Session-scoped (ephemeral) MCP servers supplied by an editor bridge (ACP).
        api.MapPost("/sessions/{id}/mcp", async (string id, SessionMcpRequest body, AgentService agents, McpManager mcp, CancellationToken ct) =>
        {
            agents.Load(id);
            var transport = body.Transport == "web" ? "web" : "command";
            if (string.IsNullOrWhiteSpace(body.Name)) throw new ArgumentException("Name is required.");
            if (transport == "command" && string.IsNullOrWhiteSpace(body.Command) && (body.Args is null || body.Args.Count == 0))
                throw new ArgumentException("Command is required.");
            if (transport == "web" && !Uri.TryCreate(body.Url, UriKind.Absolute, out _)) throw new ArgumentException("A valid URL is required.");
            var command = body.Command?.Trim() ?? "";
            if (body.Args is { Count: > 0 })
                command = (command + " " + string.Join(" ", body.Args)).Trim();
            var view = await mcp.AddEphemeralAsync(id, new McpServerConfig
            {
                Name = body.Name.Trim(),
                Transport = transport,
                Command = command,
                Url = body.Url?.Trim() ?? "",
                Token = string.IsNullOrWhiteSpace(body.Token) ? null : body.Token.Trim(),
                Env = body.Env ?? [],
            }, ct);
            return Results.Ok(view);
        });

        api.MapDelete("/sessions/{id}/mcp", async (string id, McpManager mcp) =>
        {
            await mcp.RemoveSessionAsync(id);
            return Results.NoContent();
        });

        api.MapGet("/sessions/{id}/export", (string id, AgentService agents, SofiaDb db) =>
        {
            var (session, _) = agents.Load(id);
            return Results.Ok(new { version = 1, info = session, messages = db.SessionMessages(id) });
        });

        api.MapPost("/sessions/import", (ImportRequest body, SofiaDb db, SessionStore store) =>
        {
            var workspace = (body.WorkspaceId is { } wid ? db.Workspaces.FindById(wid) : null)
                ?? db.Workspaces.FindAll().OrderBy(w => w.Order).FirstOrDefault()
                ?? throw new ArgumentException("Create a workspace first.");
            var session = store.CreateSession(workspace, body.Info.Title, body.Info);
            session.Usage = body.Info.Usage ?? new Usage();
            store.SaveSession(session);
            foreach (var m in body.Messages ?? [])
            {
                // Knowledge cards point at notes that live in this server's database; they do not travel.
                if (m.Knowledge is not null && string.IsNullOrEmpty(m.Text) && (m.ToolCalls?.Count ?? 0) == 0) continue;
                m.Knowledge = null;
                m.Id = Ids.New("msg");
                m.Seq = db.NextSeq();
                m.SessionId = session.Id;
                foreach (var call in m.ToolCalls ?? [])
                {
                    call.Arguments = call.Input ?? "{}";
                    call.Result = call.Status == "error" ? call.Error : call.Output;
                    call.Completed = true;
                    if (call.Status == "running") call.Status = "error";
                }
                // Card-only prompts are UI-only; a message that also carries text or tool calls
                // (a question card hosted by the reply) must stay in the model history.
                m.Synthetic = (m.Permission is not null || m.Question is not null || m.QuestionSet is not null)
                    && string.IsNullOrEmpty(m.Text) && (m.ToolCalls?.Count ?? 0) == 0;
                db.Messages.Insert(m);
            }
            return Results.Ok(session);
        });

        api.MapGet("/stats", (SofiaDb db) => Results.Ok(Stats(db)));
    }

    private static IEnumerable<string> Descendants(SofiaDb db, string id)
    {
        foreach (var child in db.Sessions.Find(s => s.ParentId == id).ToList())
        {
            yield return child.Id;
            foreach (var grandchild in Descendants(db, child.Id)) yield return grandchild;
        }
    }

    /// <summary>Absolute `/`-separated path of a diff entry (`FileDiff.File` is workspace-relative).</summary>
    private static string Absolute(string root, string file) =>
        Path.GetFullPath(Path.IsPathRooted(file) ? file : Path.Combine(root, file)).Replace('\\', '/');

    internal static JsonObject WithMessages(Session session, List<Message> messages)
    {
        var node = JsonSerializer.SerializeToNode(session, Json.Options)!.AsObject();
        node["messages"] = JsonSerializer.SerializeToNode(messages, Json.Options);
        return node;
    }

    private static object Stats(SofiaDb db)
    {
        var sessions = db.Sessions.FindAll().ToList();
        var prompts = db.Messages.Count(m => m.Role == "user");
        var steps = db.Messages.Count(m => m.Role == "assistant" && m.Usage != null);
        var days = db.Messages.FindAll().Select(m => m.CreatedAt.ToLocalTime().Date).Distinct().OrderByDescending(d => d).ToList();
        var streak = 0;
        var cursor = DateTime.Today;
        foreach (var day in days)
        {
            if (day == cursor) { streak++; cursor = cursor.AddDays(-1); }
            else if (day < cursor) break;
        }
        return new
        {
            sessions = sessions.Count,
            prompts,
            steps,
            tokens = new { input = sessions.Sum(s => s.Usage.Input), output = sessions.Sum(s => s.Usage.Output) },
            cost = sessions.Sum(s => s.Usage.Cost),
            activeDays = days.Count,
            streak,
        };
    }

    /// <summary>Private-network IPv4 addresses of this machine (loopback and link-local excluded), gateway-routed NICs first.</summary>
    private static IEnumerable<string> LocalAddresses()
    {
        try
        {
            return System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up
                    && n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Any(g => !g.Address.Equals(System.Net.IPAddress.Any)))
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                    && !System.Net.IPAddress.IsLoopback(a)
                    && !(a.GetAddressBytes() is [169, 254, ..]))
                .Select(a => a.ToString())
                .Distinct()
                .ToList();
        }
        catch
        {
            return [];
        }
    }
}
