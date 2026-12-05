using System.Collections.Concurrent;
using Sofia.Server.Data;
using Sofia.Server.Events;
using Sofia.Server.Infrastructure;

namespace Sofia.Server.Ide;

/// <summary>
/// Live editor state, in memory only: editors post a full snapshot of their window, the store keeps the newest one per
/// <c>editorId</c>, drops editors that stop reporting, and hands "open this file" commands back to them.
/// Nothing is persisted: a restarted server simply waits for the next report (every client sends one every 20 s).
/// </summary>
public sealed class IdeStateStore(IEventBus bus, SofiaDb db, ILogger<IdeStateStore>? log = null)
{
    /// <summary>An editor silent for this long is considered closed (clients heartbeat every 20 s).</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(90);

    /// <summary>How long a long-poll waits for a command before answering "nothing".</summary>
    public static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(25);

    /// <summary>Selected text in views (and the `ide.updated` event); the full text stays here for prompts.</summary>
    public const int PreviewChars = 2_000;

    private sealed class Entry
    {
        public IdeStateReport Report = new();
        public DateTime ReceivedAt = DateTime.UtcNow;
        public readonly ConcurrentQueue<IdeCommand> Commands = new();
        public TaskCompletionSource<IdeCommand?>? Waiter;
        public readonly object Gate = new();
    }

    private readonly ConcurrentDictionary<string, Entry> _editors = new(StringComparer.Ordinal);

    /// <summary>The master switch from the server config; checked by every route and by the tools.</summary>
    public bool Enabled
    {
        get
        {
            try
            {
                return db.GetConfig().Ide?.Enabled ?? true;
            }
            catch (Exception ex)
            {
                // A broken config row must not take the bridge (or the request) down.
                log?.LogDebug(ex, "Could not read the editor bridge setting; assuming enabled");
                return true;
            }
        }
    }

    /// <summary>Stores a snapshot from an editor and publishes it. Returns the view that was published.</summary>
    public IdeEditorView Report(IdeStateReport input)
    {
        var editorId = (input.EditorId ?? "").Trim();
        if (editorId.Length == 0) throw new ArgumentException("editorId is required.");
        if (editorId.Length > 200) throw new ArgumentException("editorId is too long.");

        var folders = new List<string>();
        foreach (var folder in input.WorkspaceFolders ?? [])
        {
            if (!TryFullPath(folder, out var resolved)) continue;
            if (!folders.Any(f => PathUtil.Same(f, resolved))) folders.Add(resolved);
        }

        var files = new List<IdeFileState>();
        foreach (var file in input.Files ?? [])
        {
            if (!TryFullPath(file.Path, out var path)) continue;
            // A file outside every folder the window has open is none of the harness' business.
            var owner = folders.FirstOrDefault(f => PathUtil.IsInside(f, path));
            if (folders.Count > 0 && owner is null) continue;
            var selections = new List<IdeSelection>();
            foreach (var selection in file.Selections ?? [])
            {
                var start = Math.Max(1, selection.StartLine);
                var end = Math.Max(start, selection.EndLine);
                var text = Text.NormalizeNewlines(selection.Text ?? "");
                selections.Add(new IdeSelection
                {
                    StartLine = start,
                    EndLine = end,
                    StartColumn = selection.StartColumn,
                    EndColumn = selection.EndColumn,
                    Text = text,
                    Chars = text.Length,
                });
            }
            var active = file.Active || (!string.IsNullOrEmpty(input.ActiveFile) && PathUtil.Same(input.ActiveFile!, path));
            files.Add(new IdeFileState
            {
                Path = path,
                RelPath = owner is null ? null : PathUtil.Relative(owner, path),
                LanguageId = Trimmed(file.LanguageId),
                Active = active,
                Dirty = file.Dirty,
                Lines = file.Lines,
                CursorLine = file.CursorLine,
                Selections = selections,
            });
        }

        var report = new IdeStateReport
        {
            EditorId = editorId,
            EditorName = Trimmed(input.EditorName) ?? "Editor",
            Kind = Trimmed(input.Kind) ?? "editor",
            WorkspaceFolders = folders,
            ActiveFile = files.FirstOrDefault(f => f.Active)?.Path,
            Files = files,
        };

        var entry = _editors.GetOrAdd(editorId, _ => new Entry());
        lock (entry.Gate)
        {
            entry.Report = report;
            entry.ReceivedAt = DateTime.UtcNow;
        }
        return Publish(entry);
    }

    /// <summary>Removes an editor (the client closed, or the user disconnected it).</summary>
    public void Forget(string editorId)
    {
        if (string.IsNullOrWhiteSpace(editorId)) return;
        if (_editors.TryRemove(editorId.Trim(), out var entry))
        {
            lock (entry.Gate) entry.Waiter?.TrySetResult(null);
            bus.Publish(EventTypes.IdeUpdated, new IdeUpdate { EditorId = editorId.Trim(), Editor = null });
        }
    }

    /// <summary>Drops editors that stopped reporting; publishes one removal per editor.</summary>
    public int Prune()
    {
        var cutoff = DateTime.UtcNow - StaleAfter;
        var removed = 0;
        foreach (var (editorId, entry) in _editors)
        {
            DateTime seen;
            lock (entry.Gate) seen = entry.ReceivedAt;
            if (seen > cutoff) continue;
            if (!_editors.TryRemove(new KeyValuePair<string, Entry>(editorId, entry))) continue;
            removed++;
            bus.Publish(EventTypes.IdeUpdated, new IdeUpdate { EditorId = editorId, Editor = null });
        }
        return removed;
    }

    /// <summary>Every live editor, or only those working under <paramref name="folder"/> (a workspace path).</summary>
    public IdeStateView State(string? folder)
    {
        Prune();
        string? target = null;
        if (!string.IsNullOrWhiteSpace(folder) && TryFullPath(folder, out var resolved)) target = resolved;

        var editors = new List<IdeEditorView>();
        foreach (var entry in _editors.Values.OrderByDescending(e => LastSeen(e)))
        {
            var view = View(entry);
            if (view is null) continue;
            if (target is null)
            {
                editors.Add(view);
                continue;
            }
            var files = view.Files.Where(f => PathUtil.IsInside(target, f.Path)).ToList();
            if (files.Count == 0 && !view.WorkspaceFolders.Any(f => PathUtil.Same(f, target))) continue;
            editors.Add(new IdeEditorView
            {
                EditorId = view.EditorId,
                EditorName = view.EditorName,
                Kind = view.Kind,
                WorkspaceFolders = view.WorkspaceFolders,
                ActiveFile = files.Any(f => f.Active) ? view.ActiveFile : null,
                Files = files,
                UpdatedAt = view.UpdatedAt,
            });
        }
        return new IdeStateView { Editors = editors };
    }

    /// <summary>The open files under one folder, full text included (prompt resolution and the `ide_state` tool).</summary>
    public List<IdeFileState> FilesFor(string folder, string? editorId = null)
    {
        if (string.IsNullOrWhiteSpace(folder) || !TryFullPath(folder, out var root)) return [];
        var files = new List<IdeFileState>();
        foreach (var entry in _editors.Values.OrderByDescending(e => LastSeen(e)))
        {
            List<IdeFileState> snapshot;
            string id;
            lock (entry.Gate)
            {
                id = entry.Report.EditorId;
                snapshot = entry.Report.Files;
            }
            if (editorId is not null && !string.Equals(id, editorId, StringComparison.Ordinal)) continue;
            foreach (var file in snapshot)
            {
                if (!PathUtil.IsInside(root, file.Path)) continue;
                files.Add(WithScope(file, root));
            }
        }
        return files;
    }

    /// <summary>
    /// The live full-text state of one file, used when a prompt references a selection without shipping its text.
    /// </summary>
    public IdeFileState? Find(string path, string? editorId = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !TryFullPath(path, out var full)) return null;
        foreach (var entry in _editors.Values.OrderByDescending(e => LastSeen(e)))
        {
            lock (entry.Gate)
            {
                if (editorId is not null && !string.Equals(entry.Report.EditorId, editorId, StringComparison.Ordinal)) continue;
                var file = entry.Report.Files.FirstOrDefault(f => PathUtil.Same(f.Path, full));
                if (file is null) continue;
                return WithScope(file, entry.Report.WorkspaceFolders.FirstOrDefault(f => PathUtil.IsInside(f, full)));
            }
        }
        return null;
    }

    /// <summary>Queues an 'open' command for the matching editors. Returns how many editors received it.</summary>
    public int Open(string path, int? line, string? editorId = null, string? workspacePath = null)
    {
        if (!Enabled) return 0;
        if (!TryFullPath(path, out var full)) throw new ArgumentException($"'{path}' is not a valid file path.");
        var command = new IdeCommand { Kind = "open", Path = full, Line = line };
        string? scope = null;
        if (!string.IsNullOrWhiteSpace(workspacePath) && TryFullPath(workspacePath, out var root)) scope = root;

        var delivered = 0;
        foreach (var entry in _editors.Values)
        {
            string id;
            List<string> folders;
            lock (entry.Gate)
            {
                id = entry.Report.EditorId;
                folders = entry.Report.WorkspaceFolders;
            }
            if (editorId is not null && !string.Equals(id, editorId, StringComparison.Ordinal)) continue;
            if (editorId is null)
            {
                // Without an explicit window, only editors that have the file open or work under it are targeted.
                var matches = scope is not null
                    ? folders.Any(f => PathUtil.IsInside(f, full) || PathUtil.Same(f, scope))
                    : folders.Any(f => PathUtil.IsInside(f, full));
                if (!matches) continue;
            }
            Deliver(entry, command);
            delivered++;
        }
        return delivered;
    }

    /// <summary>Long-poll: waits up to <see cref="PollTimeout"/> for a command queued for this editor.</summary>
    public async Task<IdeCommand?> WaitForCommandAsync(string editorId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(editorId)) return null;
        if (!_editors.TryGetValue(editorId.Trim(), out var entry)) return null;
        if (entry.Commands.TryDequeue(out var queued)) return queued;

        var waiter = new TaskCompletionSource<IdeCommand?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (entry.Gate)
        {
            // Re-check under the lock: a command may have been queued between the dequeue and here.
            if (entry.Commands.TryDequeue(out var late))
            {
                return late;
            }
            entry.Waiter = waiter;
        }

        try
        {
            var delay = Task.Delay(PollTimeout, ct);
            var finished = await Task.WhenAny(waiter.Task, delay);
            if (finished == waiter.Task && waiter.Task.IsCompletedSuccessfully) return waiter.Task.Result;
            return null;
        }
        finally
        {
            lock (entry.Gate) if (ReferenceEquals(entry.Waiter, waiter)) entry.Waiter = null;
        }
    }

    private static void Deliver(Entry entry, IdeCommand command)
    {
        TaskCompletionSource<IdeCommand?>? waiter;
        lock (entry.Gate)
        {
            waiter = entry.Waiter;
            entry.Waiter = null;
        }
        if (waiter is null)
        {
            entry.Commands.Enqueue(command);
            return;
        }
        waiter.TrySetResult(command);
    }

    private IdeEditorView Publish(Entry entry)
    {
        var view = View(entry)!;
        bus.Publish(EventTypes.IdeUpdated, new IdeUpdate { EditorId = view.EditorId, Editor = view });
        return view;
    }

    private IdeEditorView? View(Entry entry)
    {
        IdeStateReport report;
        DateTime seen;
        lock (entry.Gate)
        {
            report = entry.Report;
            seen = entry.ReceivedAt;
        }
        if (string.IsNullOrEmpty(report.EditorId)) return null;
        var files = report.Files.Select(f =>
        {
            var scope = report.WorkspaceFolders.FirstOrDefault(folder => PathUtil.IsInside(folder, f.Path));
            return WithScope(f, scope, preview: true);
        }).ToList();
        return new IdeEditorView
        {
            EditorId = report.EditorId,
            EditorName = report.EditorName,
            Kind = report.Kind,
            WorkspaceFolders = report.WorkspaceFolders,
            ActiveFile = report.ActiveFile,
            Files = files,
            UpdatedAt = seen,
        };
    }

    /// <summary>Copies a file state with `relPath` resolved against <paramref name="scope"/> and selections capped.</summary>
    private static IdeFileState WithScope(IdeFileState file, string? scope, bool preview = false) => new()
    {
        Path = file.Path,
        RelPath = scope is null ? file.RelPath : PathUtil.Relative(scope, file.Path),
        LanguageId = file.LanguageId,
        Active = file.Active,
        Dirty = file.Dirty,
        Lines = file.Lines,
        CursorLine = file.CursorLine,
        Selections = file.Selections.Select(s =>
        {
            var text = s.Text ?? "";
            var truncated = preview && text.Length > PreviewChars;
            return new IdeSelection
            {
                StartLine = s.StartLine,
                EndLine = s.EndLine,
                StartColumn = s.StartColumn,
                EndColumn = s.EndColumn,
                Text = truncated ? text[..PreviewChars] : text,
                Chars = s.Chars > 0 ? s.Chars : text.Length,
                Truncated = truncated,
            };
        }).ToList(),
    };

    private static DateTime LastSeen(Entry entry)
    {
        lock (entry.Gate) return entry.ReceivedAt;
    }

    private static bool TryFullPath(string? path, out string full)
    {
        full = "";
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var expanded = path.StartsWith('~')
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.TrimStart('~', '/', '\\'))
                : path;
            // Reject virtual documents (untitled:, vscode-remote:, output:) instead of inventing local paths for them.
            if (expanded.Contains("://", StringComparison.Ordinal) || Path.GetInvalidPathChars().Any(expanded.Contains)) return false;
            if (expanded.Length > 1 && expanded[1] == ':' && !OperatingSystem.IsWindows()) { /* Windows path on a Unix host: keep it, PathUtil handles the comparison. */ }
            full = PathUtil.Normalize(expanded);
            return full.Length > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? Trimmed(string? value)
    {
        var trimmed = (value ?? "").Trim();
        return trimmed.Length == 0 ? null : (trimmed.Length > 60 ? trimmed[..60] : trimmed);
    }
}

/// <summary>Publishes editor removals on time, so a crashed editor does not leave phantom chips in the UI.</summary>
public sealed class IdeJanitor(IdeStateStore store, ILogger<IdeJanitor> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    if (store.Prune() > 0) log.LogDebug("Removed stale editor bridge entries");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning(ex, "Editor bridge pruning failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
    }
}
