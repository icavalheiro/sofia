using System.Collections.Concurrent;
using System.Text.Json;
using Sofia.Server.Context;
using Sofia.Server.Data;
using Sofia.Server.Domain;
using Sofia.Server.Events;
using Sofia.Server.Infrastructure;
using Sofia.Server.Providers;

namespace Sofia.Server.Agent;

public sealed record SessionReference(string Id, string Title);

public sealed record PromptInput(
    string Text,
    List<string>? Attachments = null,
    string? Delivery = null,
    string? ModelId = null,
    string? Agent = null,
    string? PermissionMode = null,
    string? ReasoningMode = null,
    string? Language = null,
    List<SessionReference>? References = null,
    List<EditorContextInput>? EditorContext = null);

/// <summary>
/// An editor selection the user chose to send with a prompt (from the composer's editor strip). <c>Text</c> is optional:
/// when it is empty the server takes the selection from the live editor state, so the code always matches what the user
/// is looking at (and unsaved buffers are included).
/// </summary>
public sealed record EditorContextInput(
    string Path,
    int StartLine = 1,
    int EndLine = 1,
    string? Text = null,
    string? LanguageId = null,
    bool Dirty = false,
    string? EditorId = null,
    string? EditorName = null);

public sealed class ConflictException(string message) : Exception(message);

public sealed class NotFoundException(string message) : Exception(message);

/// <summary>Owns the active runs: prompts, steering, abort, approvals, answers, compaction, revert.</summary>
public sealed class AgentService(RunServices services, CommandService commands, IHostApplicationLifetime lifetime, KeepAwakeService awake, ILogger<AgentService> log)
{
    private static readonly HashSet<string> PermissionModes = ["read-only", "ask", "plan", "workspace", "full"];
    private static readonly HashSet<string> ReasoningModes = ["off", "low", "medium", "high", "xhigh"];

    private readonly ConcurrentDictionary<string, SessionRun> _runs = new();
    private readonly ConcurrentDictionary<string, byte> _reviewing = new();
    private readonly object _gate = new();

    private SofiaDb Db => services.Db;
    private SessionStore Store => services.Store;

    public bool IsActive(string sessionId) => _runs.ContainsKey(sessionId);

    public (Session Session, Workspace Workspace) Load(string sessionId)
    {
        var session = Db.Sessions.FindById(sessionId) ?? throw new NotFoundException("Session not found.");
        var workspace = Db.Workspaces.FindById(session.WorkspaceId) ?? throw new NotFoundException("Workspace not found.");
        // Active runs own the live session object; always hand that one out while running.
        if (_runs.TryGetValue(sessionId, out var run)) session = run.Session;
        session.SandboxEffective = SandboxPolicy.Resolve(Db.GetConfig(), workspace, session) is not null;
        return (session, workspace);
    }

    /// <summary>Applies per-prompt overrides (model, agent, modes) to the session.</summary>
    public Session ApplySettings(Session session, string? modelId, string? agent, string? permissionMode, string? reasoningMode, string? title = null, bool? sandbox = null)
    {
        var changed = false;
        if (!string.IsNullOrWhiteSpace(modelId) && modelId != session.ModelId)
        {
            if (services.Providers.Resolve(modelId) is not { } resolved) throw new ArgumentException($"Unknown model '{modelId}'.");
            if (Db.GetConfig().DisabledModels.Contains(modelId)) throw new ArgumentException($"Model '{modelId}' is disabled in Settings.");
            session.ModelId = modelId;
            session.Context.Limit = resolved.Model.ContextLength;
            changed = true;
        }
        if (!string.IsNullOrWhiteSpace(agent) && agent != session.Agent)
        {
            var workspaceDir = Db.Workspaces.FindById(session.WorkspaceId) is { IsFolder: true } ws ? ws.Path : null;
            if (services.AgentCatalog.Find(agent, workspaceDir) is null) throw new ArgumentException($"Unknown agent '{agent}'.");
            session.Agent = agent;
            changed = true;
        }
        if (!string.IsNullOrWhiteSpace(permissionMode) && permissionMode != session.PermissionMode)
        {
            if (!PermissionModes.Contains(permissionMode)) throw new ArgumentException($"Unknown permission mode '{permissionMode}'.");
            session.PermissionMode = permissionMode;
            changed = true;
        }
        if (!string.IsNullOrWhiteSpace(reasoningMode) && reasoningMode != session.ReasoningMode)
        {
            if (!ReasoningModes.Contains(reasoningMode)) throw new ArgumentException($"Unknown reasoning mode '{reasoningMode}'.");
            session.ReasoningMode = reasoningMode;
            changed = true;
        }
        if (!string.IsNullOrWhiteSpace(title) && title.Trim() != session.Title)
        {
            session.Title = title.Trim();
            changed = true;
        }
        if (sandbox != session.Sandbox)
        {
            session.Sandbox = sandbox;
            changed = true;
        }
        session.SandboxEffective = SandboxPolicy.Resolve(Db.GetConfig(), Db.Workspaces.FindById(session.WorkspaceId), session) is not null;
        if (changed) Store.SaveSession(session);
        return session;
    }

    public string Prompt(string sessionId, PromptInput input, string? expanded = null)
    {
        var (session, workspace) = Load(sessionId);
        ApplySettings(session, input.ModelId, input.Agent, input.PermissionMode, input.ReasoningMode, null, session.Sandbox);
        if (!string.IsNullOrWhiteSpace(input.Language) && input.Language.Trim() != session.Language)
        {
            session.Language = input.Language.Trim();
            Store.SaveSession(session);
        }
        var attachments = (input.Attachments ?? [])
            .Select(id => Db.Attachments.FindById(id) ?? throw new ArgumentException($"Unknown attachment '{id}'."))
            .ToList();
        if (string.IsNullOrWhiteSpace(input.Text) && attachments.Count == 0) throw new ArgumentException("The prompt is empty.");

        var expandedText = expanded;
        if (input.References is { Count: > 0 })
        {
            var refs = string.Join("\n", input.References.Select(r => $"<session_reference id=\"{r.Id}\" title=\"{r.Title}\" />"));
            if (expandedText is null) expandedText = ExpandPrompt(session, workspace, input.Text);
            expandedText = $"{(expandedText ?? input.Text).TrimEnd()}\n\n<session_references>\n{refs}\nThe user referenced past sessions above. When the request depends on them, read each one with the `session_read` tool (sessionId: the reference's id) before answering.\n</session_references>";
        }
        if (expandedText is null) expandedText = ExpandPrompt(session, workspace, input.Text);
        var editorContext = ResolveEditorContext(workspace, input.EditorContext);
        if (editorContext.Count > 0)
            expandedText = $"{(expandedText ?? input.Text).TrimEnd()}\n\n{Ide.EditorContextFormat.Block(editorContext)}";

        var prompt = new PendingPrompt(Ids.New("msg"), "prompt", input.Text.Trim(), expandedText, attachments)
        {
            EditorContext = editorContext.Count > 0 ? editorContext : null,
        };
        var steer = input.Delivery == "steer";
        lock (_gate)
        {
            if (_runs.TryGetValue(sessionId, out var active))
            {
                // A message typed while the agent waits on a question answers it.
                if (input.Delivery != "queue" && active.HasPendingQuestion && attachments.Count == 0)
                {
                    Store.AddMessage(active.Session, new Message { Id = prompt.MessageId, Role = "user", Text = prompt.Text, Synthetic = true });
                    active.AnswerPendingWithText(prompt.Text);
                    return prompt.MessageId;
                }
                if (active.TryEnqueue(prompt, steer)) return prompt.MessageId;
            }
            StartRun(session, workspace, prompt);
        }
        return prompt.MessageId;
    }

    private void StartRun(Session session, Workspace workspace, PendingPrompt first)
    {
        var run = new SessionRun(services, this, session, workspace, null, lifetime.ApplicationStopping);
        run.TryEnqueue(first with { Announce = false }, steer: false);
        _runs[session.Id] = run;
        awake.SetBusy(true);
        run.Start();
    }

    /// <summary>
    /// Turns the composer's editor selections into stored refs: paths are scoped to the workspace, missing text is taken
    /// from the live editor state (so unsaved buffers are honoured) and every selection is capped by the config.
    /// </summary>
    private List<EditorContextRef> ResolveEditorContext(Workspace workspace, List<EditorContextInput>? items)
    {
        if (items is null || items.Count == 0) return [];
        if (!workspace.IsFolder)
            throw new ArgumentException("Editor selections can only be attached to a conversation inside a folder workspace.");
        var config = Db.GetConfig();
        if (!(config.Ide?.Enabled ?? true))
            throw new ArgumentException("The editor bridge is disabled in Settings.");
        var max = Math.Clamp(config.Ide?.MaxSelectionChars ?? 20_000, 200, 200_000);

        var result = new List<EditorContextRef>();
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Path)) continue;
            string path;
            try { path = PathUtil.Normalize(item.Path); }
            catch (Exception) { throw new ArgumentException($"Editor context path '{item.Path}' is not a valid path."); }
            if (!PathUtil.IsInside(workspace.Path, path))
                throw new ArgumentException($"Editor context path '{item.Path}' is outside the workspace ({workspace.Path}).");

            var start = Math.Max(1, item.StartLine);
            var end = Math.Max(start, item.EndLine);
            var text = item.Text;
            var language = item.LanguageId;
            var dirty = item.Dirty;
            var editorName = item.EditorName;
            if (string.IsNullOrEmpty(text))
            {
                // The composer only sends references: the code (and the line range) come from the live editor state.
                var live = services.Ide.Find(path, item.EditorId);
                var selection = live?.Selections.FirstOrDefault(s => s.StartLine == start && s.EndLine == end)
                    ?? live?.Selections.FirstOrDefault();
                if (live is not null)
                {
                    if (selection is not null)
                    {
                        text = selection.Text;
                        start = selection.StartLine;
                        end = selection.EndLine;
                    }
                    language ??= live.LanguageId;
                    dirty |= live.Dirty;
                }
            }
            text = Text.NormalizeNewlines(text ?? "");
            var truncated = false;
            if (text.Length > max)
            {
                text = text[..max];
                truncated = true;
            }
            result.Add(new EditorContextRef
            {
                Path = path,
                RelPath = PathUtil.Relative(workspace.Path, path),
                LanguageId = language,
                StartLine = start,
                EndLine = end,
                Text = text,
                Dirty = dirty,
                EditorName = string.IsNullOrWhiteSpace(editorName) ? null : editorName.Trim(),
                Truncated = truncated,
            });
        }
        return result;
    }

    /// <summary>
    /// Expands a normal prompt for the model: `@path/to/file` references inside the workspace are appended as
    /// `&lt;file&gt;` blocks (read-only, no shell injection) and `@agent` mentions get a delegation note.
    /// Returns null when nothing changed, so the original text is used as-is.
    /// </summary>
    private string? ExpandPrompt(Session session, Workspace workspace, string text)
    {
        var trimmed = text.Trim();
        var dir = workspace.IsFolder ? workspace.Path : null;
        var changed = false;
        var expanded = trimmed;

        // `@path/to/file` references: append the file contents (no shell injection, no permission prompt).
        if (dir is not null)
        {
            var shell = ProcessRunner.ResolveShell(Db.GetConfig().Shell);
            var sessionSandbox = SandboxPolicy.Resolve(Db.GetConfig(), workspace, session);
            var withFiles = CommandService.ExpandDynamicAsync(trimmed, dir, false, shell, CancellationToken.None, sessionSandbox)
                .GetAwaiter().GetResult();
            if (withFiles != trimmed)
            {
                expanded = withFiles;
                changed = true;
            }
        }

        // `@agent` mentions: hand the work to the mentioned subagents with the `task` tool.
        if (dir is not null)
        {
            var catalog = services.AgentCatalog;
            var active = catalog.Get(session.Agent, dir);
            if (active.HasTaskTool)
            {
                var mentioned = catalog.Mentions(trimmed, dir)
                    .Where(a => a.ReadOnly || active.Tools.Contains("task")).ToList();
                if (mentioned.Count > 0)
                {
                    expanded = $"{expanded.Trim()}\n\n<agent_mentions>\n{AgentCatalog.DelegationHint(mentioned.Select(a => a.Id))}\n</agent_mentions>";
                    changed = true;
                }
            }
        }

        return changed ? expanded : null;
    }

    public async Task<string> CommandAsync(string sessionId, string name, string? arguments, List<string>? attachments = null, CancellationToken ct = default)
    {
        var (session, workspace) = Load(sessionId);
        if (name == "compact")
        {
            Compact(sessionId);
            return "";
        }
        var dir = workspace.IsFolder ? workspace.Path : null;
        var command = commands.List(dir).FirstOrDefault(c => c.Name == name)
            ?? throw new NotFoundException($"Unknown command '/{name}'.");
        var catalog = services.AgentCatalog;
        var target = command.Agent is { } wanted
            ? catalog.Find(wanted, dir) ?? throw new ArgumentException($"Command '/{name}' uses unknown agent '{wanted}'.")
            : null;
        var args = arguments?.Trim() ?? "";
        var display = $"/{name}{(args.Length > 0 ? " " + args : "")}";

        // Shell injection (!`cmd`) only runs without asking where shell commands are free: full and workspace access.
        var text = await CommandService.ExpandDynamicAsync(CommandService.Expand(command.Template, args), dir,
            session.PermissionMode is "full" or "workspace", ProcessRunner.ResolveShell(Db.GetConfig().Shell), ct,
            SandboxPolicy.Resolve(Db.GetConfig(), workspace, session));

        // A subtask (or a subagent-only agent) is delegated through `task`; any other agent takes over the session.
        string? delegateTo = null;
        if (command.Subtask || target?.Mode == "subagent")
            delegateTo = target is null ? "general" : target.IsDelegable ? target.Id : null;
        var switchTo = target is not null && delegateTo is null ? target.Id : null;
        if (delegateTo is not null && catalog.Get(switchTo ?? session.Agent, dir).HasTaskTool)
            text = $"Run the task below as a subtask: call the `task` tool with agent \"{delegateTo}\", passing the task as its prompt with every detail it needs, then report the result to the user.\n\n<task>\n{text}\n</task>";
        return Prompt(session.Id, new PromptInput(display, attachments, Agent: switchTo, ModelId: command.Model), text);
    }

    internal SessionRun CreateChildRun(Session child, Workspace workspace, SessionRun root, CancellationToken parent)
    {
        var run = new SessionRun(services, this, child, workspace, root, parent);
        _runs[child.Id] = run;
        return run;
    }

    internal void Finished(SessionRun run)
    {
        var childrenLive = false;
        lock (_gate)
        {
            _runs.TryRemove(new KeyValuePair<string, SessionRun>(run.Session.Id, run));
            childrenLive = _runs.Values.Any(r => r.Session.ParentId == run.Session.Id || (r.Root.Session.Id == run.Session.Id && r.Session.Id != run.Session.Id));
            awake.SetBusy(!_runs.IsEmpty || childrenLive);
        }
        // Only a top-level run that ended normally is worth learning from; subagents report to their parent.
        // Defer the learning hook while background children are still live.
        if (run.Root == run && run.Session.ParentId is null && run.LastError is null && !run.WasAborted && !childrenLive)
            _ = ReviewAsync(run.Session.Id, run.Workspace);
    }

    /// <summary>Background knowledge review: never blocks or fails the conversation it learns from.</summary>
    private async Task ReviewAsync(string sessionId, Workspace workspace)
    {
        if (!Db.GetConfig().Knowledge || !_reviewing.TryAdd(sessionId, 0)) return;
        var ct = lifetime.ApplicationStopping;
        try
        {
            var session = Db.Sessions.FindById(sessionId);
            if (session is null) return;
            var (drafts, upTo) = await services.Knowledge.ExtractAsync(session, workspace, ct);
            // A newer run may own the live session object by now; always write through that one.
            var live = Db.Sessions.FindById(sessionId) is null ? null : Load(sessionId).Session;
            if (live is null) return;
            live.KnowledgeSeq = Math.Max(live.KnowledgeSeq, upTo);
            if (drafts.Count > 0) services.Knowledge.Commit(live, workspace, drafts);
            else Store.SaveSession(live, publish: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogDebug(ex, "Knowledge review of session {Session} failed", sessionId);
        }
        finally
        {
            _reviewing.TryRemove(sessionId, out _);
        }
    }

    public void Abort(string sessionId)
    {
        if (_runs.TryGetValue(sessionId, out var run)) run.Abort();
        // Cascade to all descendant runs (live children).
        foreach (var child in _runs.Values.Where(r => r.Session.ParentId == sessionId || r.Root.Session.Id == sessionId).ToList())
            if (child.Session.Id != sessionId) Abort(child.Session.Id);
    }

    /// <summary>Removes a follow-up that is still waiting in the inbox (steer or queued) before it reaches the model.</summary>
    public void RemoveQueuedMessage(string sessionId, string messageId)
    {
        if (!_runs.TryGetValue(sessionId, out var run)) throw new ConflictException("This message is no longer queued.");
        if (run.IsFinished) throw new ConflictException("The run has ended.");
        if (!run.TryRemoveQueued(messageId)) throw new NotFoundException("Queued message not found.");
    }

    public void ReplyPermission(string sessionId, string requestId, string decision)
    {
        if (decision is not ("once" or "always" or "reject")) throw new ArgumentException("decision must be once, always or reject.");
        if (!_runs.TryGetValue(sessionId, out var run) || !run.ReplyPermission(requestId, decision))
            throw new ConflictException("This permission request is no longer pending.");
    }

    public void Answer(string sessionId, string formId, List<JsonElement?> answers, string? extra = null)
    {
        var values = answers.Select(a => a switch
        {
            null => null,
            { ValueKind: JsonValueKind.Array } arr => string.Join(", ", arr.EnumerateArray().Select(x => x.ToString())),
            { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
            { } v => v.ToString(),
        }).ToList();
        if (!_runs.TryGetValue(sessionId, out var run) || !run.Answer(formId, values, extra))
            throw new ConflictException("This question is no longer pending.");
    }

    public void Compact(string sessionId)
    {
        var (session, workspace) = Load(sessionId);
        lock (_gate)
        {
            if (_runs.TryGetValue(sessionId, out var active) && active.TryEnqueue(PendingPrompt.Compact(), steer: false)) return;
            StartRun(session, workspace, PendingPrompt.Compact());
        }
    }

    /// <summary>Regenerates the next assistant step from the current history without adding a user turn.</summary>
    public string Continue(string sessionId)
    {
        var (session, workspace) = Load(sessionId);
        if (IsActive(sessionId)) throw new ConflictException("Stop the running reply before continuing.");
        var prompt = PendingPrompt.Continue();
        lock (_gate)
        {
            StartRun(session, workspace, prompt);
        }
        return prompt.MessageId;
    }

    /// <summary>
    /// Retries the exact message the user clicked: for a user message it is removed and re-sent; for an assistant
    /// (LLM) message the reply is regenerated from the history up to that point. Files are restored either way.
    /// </summary>
    public string Retry(string sessionId, string messageId)
    {
        var (session, _) = Load(sessionId);
        if (IsActive(sessionId)) throw new ConflictException("Stop the running reply before retrying.");
        var target = Db.Messages.FindById(messageId);
        if (target is null || target.SessionId != sessionId) throw new NotFoundException("Message not found in this session.");

        Revert(sessionId, messageId);

        if (target.Role == "user")
        {
            var attachments = target.Attachments?.Select(a => a.Id).ToList();
            return Prompt(sessionId, new PromptInput(target.Text, attachments, Delivery: "prompt"));
        }

        var (session2, workspace2) = Load(sessionId);
        var prompt = PendingPrompt.Continue();
        lock (_gate)
        {
            StartRun(session2, workspace2, prompt);
        }
        return prompt.MessageId;
    }

    public (List<string> Removed, List<string> Restored) Revert(string sessionId, string messageId)
    {
        var (session, _) = Load(sessionId);
        if (IsActive(sessionId)) throw new ConflictException("Stop the running reply before reverting.");
        var target = Db.Messages.FindById(messageId);
        if (target is null || target.SessionId != sessionId) throw new NotFoundException("Message not found in this session.");
        var transcript = Db.SessionMessages(sessionId);
        var removed = transcript.Where(m => m.Seq >= target.Seq).Select(m => m.Id).ToList();
        var restored = services.Changes.Revert(sessionId, target.Seq);

        // A compaction keeps the folded messages only as a summary. Cutting the summary away has to bring the
        // originals back, otherwise the transcript stays on screen while the model sees an empty conversation.
        var survived = transcript.Where(m => m.Seq < target.Seq).ToList();
        foreach (var m in SessionStore.UnfoldWithoutSummary(transcript, target.Seq))
            Store.UpdateMessage(session, m);

        // Subfolder instructions that rode on a deleted message are gone from the model's view: forget them so the
        // next touch of the folder injects them again instead of assuming the model already saw them.
        if (session.SubContextFiles is { Count: > 0 } sub)
            foreach (var key in sub.Where(kv => kv.Value.Seq >= target.Seq).Select(kv => kv.Key).ToList())
                sub.Remove(key);

        // Pruning is a view over the history: reverting into the pruned range undoes it (the next big step prunes
        // again), so the restored conversation reaches the model complete.
        if (session.PrunedThroughSeq >= target.Seq) session.PrunedThroughSeq = 0;

        Store.DeleteMessages(session, removed);
        // An empty conversation still pays for its frozen prefix (system prompt + tool schemas); when messages
        // survive they are replayed, so the meter has to count them too or it under-reports what the next request sends.
        session.Context.Used = ContextUsed(session, survived);
        Store.SaveSession(session);
        return (removed, restored);
    }

    /// <summary>Token estimate of what the session would send right now (frozen prefix + history + older images).</summary>
    private int ContextUsed(Session session, List<Message> messages)
    {
        var used = session.Context.SystemTokens + session.Context.ToolTokens;
        if (services.Providers.Resolve(session.ModelId)?.Model is not { } model) return used;
        HistoryBuilder.PruneOptions? prune = session.PrunedThroughSeq > 0
            ? new HistoryBuilder.PruneOptions(session.PrunedThroughSeq, Db.GetConfig().PruneMinChars)
            : null;
        var (estimate, images) = HistoryBuilder.EstimateBreakdown(messages, model, true, prune);
        return used + estimate + images * 1000;
    }

    public Session Branch(string sessionId, string messageId)
    {
        var (session, workspace) = Load(sessionId);
        if (IsActive(sessionId)) throw new ConflictException("Stop the running reply before branching.");
        var target = Db.Messages.FindById(messageId);
        if (target is null || target.SessionId != sessionId) throw new NotFoundException("Message not found in this session.");
        return Store.BranchSession(session, workspace, target);
    }

    public Dictionary<string, string> Statuses()
    {
        var result = new Dictionary<string, string>();
        foreach (var run in _runs.Values) result[run.Session.Id] = run.Session.Status;
        foreach (var s in Db.Sessions.Find(s => s.Status == SessionStatus.Error)) result.TryAdd(s.Id, s.Status);
        return result;
    }
}

/// <summary>Event-driven title: the first user message names a fresh conversation.</summary>
public sealed class TitleHandler(AgentService agents, SessionStore store, ChatTitleService titles) : IEventHandler
{
    public Task HandleAsync(SofiaEvent e, CancellationToken ct)
    {
        if (e.Type != EventTypes.MessageCreated || e.SessionId is null) return Task.CompletedTask;
        if (!e.Data.TryGetProperty("role", out var role) || role.GetString() != "user") return Task.CompletedTask;
        Session session;
        try
        {
            // While a run is active this is the run's live object, so its later saves keep the title.
            session = agents.Load(e.SessionId).Session;
        }
        catch (NotFoundException)
        {
            return Task.CompletedTask;
        }
        if (session.Title != Session.Defaults.Title) return Task.CompletedTask;
        var text = e.Data.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        // Subagent children are named after their task description already: keep the cheap first-line title there.
        if (session.ParentId is not null)
        {
            var quick = ChatTitleService.FirstLineTitle(text);
            if (quick.Length == 0) return Task.CompletedTask;
            session.Title = quick;
            store.SaveSession(session);
            return Task.CompletedTask;
        }
        // A live run names its own fresh conversation before starting work, from the text the model will actually read
        // (a slash command contributes its expanded instructions, which this event's `text` does not carry): while a
        // run is live it owns the naming.
        if (agents.IsActive(session.Id)) return Task.CompletedTask;
        // Background path for a first message that never went through a run.
        _ = titles.NameAsync(session, text, ct);
        return Task.CompletedTask;
    }
}
