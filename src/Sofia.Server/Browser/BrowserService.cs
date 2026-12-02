using System.Collections.Concurrent;
using Microsoft.Playwright;
using Sofia.Server.Data;
using Sofia.Server.Domain;
using Sofia.Server.Events;
using Sofia.Server.Infrastructure;

namespace Sofia.Server.Browser;

/// <summary>
/// Owns one real browser window per conversation: the installed Chrome-family browser Sofia starts itself and drives
/// over CDP, or the installed Firefox driven over WebDriver BiDi. Nothing is streamed to the UI — the user works in
/// the window and the agent sees the page through snapshots and screenshots. A window is only closed when the user
/// closes it, the agent asks for it, or its conversation is deleted.
/// </summary>
public sealed class BrowserService(SofiaDb db, SofiaOptions options, IEventBus bus, ILogger<BrowserService> log) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, BrowserSession> _sessions = new();
    private readonly SemaphoreSlim _launch = new(1, 1);
    private IPlaywright? _playwright;
    private BrowserLauncher? _launcher;

    /// <summary>Profile directories live inside SOFIA_HOME, one per session and engine.</summary>
    public string BrowsersRoot => Path.Combine(options.DataDir, "browsers");

    /// <summary>True when Sofia opens browsers without a window (Docker, CI, SOFIA_BROWSER_HEADLESS=1).</summary>
    public static bool Headless => BrowserLauncher.IsHeadlessDefault();

    /// <summary>Engines installed on the machine running the server.</summary>
    public IReadOnlyList<BrowserEngine> Installed() => BrowserCatalog.Detect();

    public BrowserSession? Find(string sessionId) => _sessions.TryGetValue(sessionId, out var session) ? session : null;

    /// <summary>
    /// Every browser window Sofia launched for this data dir, live or not, with its conversation, debug port and
    /// idle state. Reading it never opens a window: it walks the recorded profiles and asks their DevTools
    /// endpoint (the <c>windows</c> action and the refusals use it).
    /// </summary>
    public IReadOnlyList<BrowserWindowInfo> Windows()
    {
        var now = DateTimeOffset.UtcNow;
        var tracked = _sessions.Values.ToList();
        var list = new List<BrowserWindowInfo>();
        foreach (var (profileDir, instance) in BrowserInstanceStore.Enumerate(BrowsersRoot))
        {
            var live = instance.Port > 0 && BrowserInstanceStore.IsDevToolsEndpoint(instance.Port);
            var session = tracked.FirstOrDefault(s => string.Equals(s.ProfileDir, profileDir, PathComparison));
            var targets = live ? BrowserWindows.ReadTargets(instance.Port) : [];
            list.Add(BrowserWindows.Into(profileDir, instance, session, live, now,
                targets.Count > 0 ? targets[0].Url : null,
                targets.Count > 0 ? targets[0].Title : null));
        }
        return [.. list.OrderByDescending(window => window.LastUsedAt)];
    }

    /// <summary>
    /// Takes over a live window for <paramref name="sessionId"/> (the <c>attach</c> action). The target is
    /// <c>latest</c>, <c>session:&lt;id&gt;</c> or <c>port:&lt;n&gt;</c>; a window another conversation is driving
    /// is refused so two agents never fight over one page.
    /// </summary>
    public async Task<(BrowserSession Session, string Report)> AttachAsync(string sessionId, string? workspaceId, string? target, CancellationToken ct)
    {
        var wanted = BrowserWindows.ParseTarget(target);
        await _launch.WaitAsync(ct);
        try
        {
            // A conversation that already owns a window has nothing to attach to (the caller wanted a specific one).
            var now = DateTimeOffset.UtcNow;
            var candidates = Windows().Where(window => wanted.Kind switch
            {
                BrowserTargetKind.Session => window.SessionId == wanted.SessionId,
                BrowserTargetKind.Port => window.Port == wanted.Port,
                _ => true,
            }).ToList();
            if (candidates.Count == 0)
                throw new InvalidOperationException(
                    $"No Sofia browser window matching {wanted.Describe()} is recorded for this data dir. " +
                    $"{BrowserWindows.Describe(Windows(), sessionId, now)}");

            string? refusal = null;
            foreach (var window in candidates)
            {
                if (window.SessionId == sessionId && Find(sessionId) is { } own)
                    return (own, $"{own.EngineId} window of this conversation is already under control.");
                var owner = db.Sessions.FindById(window.SessionId);
                if (!BrowserWindows.CanTakeOver(window, owner is not null, now, out var why))
                {
                    refusal ??= why;
                    continue;
                }
                var session = await ClaimAsync(window, sessionId, workspaceId, ct);
                var page = session.Pages.Count > 0 ? $" showing {session.Page.Url}" : " with no page";
                return (session, $"Took over the {session.EngineId} window of {window.SessionId}{page} " +
                                 $"(port {window.Port}{(window.Pid > 0 ? $", pid {window.Pid}" : "")}). It is now this conversation's window.");
            }
            throw new InvalidOperationException(refusal ?? $"No Sofia browser window matching {wanted.Describe()} can be claimed.");
        }
        finally
        {
            _launch.Release();
        }
    }

    /// <summary>
    /// Connects to <paramref name="window"/> and makes it <paramref name="sessionId"/>'s window: the tracked session
    /// is re-keyed (keeps its tabs, console log and emulated viewport) or a new one is created for the claimed port.
    /// </summary>
    private async Task<BrowserSession> ClaimAsync(BrowserWindowInfo window, string sessionId, string? workspaceId, CancellationToken ct)
    {
        var tracked = _sessions.Values.FirstOrDefault(s => string.Equals(s.ProfileDir, window.ProfileDir, PathComparison));
        if (tracked is not null)
        {
            _sessions.TryRemove(tracked.Id, out var removed);
            tracked.Rebind(sessionId, workspaceId);
            if (removed is not null) _sessions[sessionId] = removed;
            return _sessions[sessionId];
        }

        var instance = BrowserInstanceStore.Read(window.ProfileDir) ?? new BrowserInstance
        {
            Engine = window.Engine,
            Port = window.Port,
            SessionId = window.SessionId,
            StartedAt = window.StartedAt,
        };
        instance = instance with { Port = window.Port, SessionId = sessionId };
        var engine = BrowserCatalog.Detect().FirstOrDefault(e => e.Id == window.Engine)
                     ?? new BrowserEngine(window.Engine, BrowserEngine.ChromiumKind, instance.Executable);
        var launcher = await GetLauncherAsync();
        var session = await StartSessionAsync(await launcher.AttachChromiumAsync(engine, instance, window.ProfileDir, ct), sessionId, workspaceId);
        if (!_sessions.TryAdd(sessionId, session))
        {
            await session.DisposeAsync();
            return _sessions[sessionId];
        }
        BrowserInstanceStore.Write(window.ProfileDir, new BrowserInstance
        {
            Engine = window.Engine,
            Executable = engine.Path,
            Pid = window.Pid,
            Port = window.Port,
            SessionId = sessionId,
            StartedAt = window.StartedAt,
        });
        session.Publish(open: true);
        log.LogInformation("Moved the {Engine} window (port {Port}) to session {Session}", window.Engine, window.Port, sessionId);
        return session;
    }

    /// <summary>
    /// Returns the conversation's window, opening one when needed. <paramref name="engineId"/> overrides the
    /// configured default ("auto" by default) and is validated against what is installed.
    /// </summary>
    public async Task<BrowserSession> EnsureAsync(string sessionId, string? workspaceId, string? engineId, CancellationToken ct)
    {
        if (_sessions.TryGetValue(sessionId, out var existing)) return existing;
        await _launch.WaitAsync(ct);
        try
        {
            if (_sessions.TryGetValue(sessionId, out existing)) return existing;

            var headless = BrowserLauncher.IsHeadlessDefault();
            var installed = BrowserCatalog.Detect();
            var requested = string.IsNullOrWhiteSpace(engineId) ? db.GetConfig().DefaultBrowser : engineId;
            // With no engine installed at all the headless path may still use Playwright's bundled Chromium; a
            // windowed session cannot, so it fails with an actionable message.
            var engine = installed.Count > 0 ? BrowserCatalog.Resolve(requested, installed) : null;
            if (engine is null && !headless) throw new InvalidOperationException(BrowserCatalog.MissingMessage(requested));

            var session = await TryAttachAsync(sessionId, workspaceId, ct);
            // The record can be gone while the window is still there (a lost instance.json, a server that died
            // mid-launch): Chromium's own DevToolsActivePort is enough to take the profile back.
            var profileDir = ProfileDir(sessionId, engine?.Id ?? "chromium");
            if (session is null && engine is not { IsChromium: false })
                session = await TryAttachProfileAsync(profileDir, sessionId, workspaceId, ct);
            if (session is null)
            {
                var launcher = await GetLauncherAsync();
                Directory.CreateDirectory(profileDir);
                BrowserHandle? handle = null;
                try
                {
                    handle = engine is null
                        ? await launcher.LaunchBundledChromiumAsync(profileDir, ct)
                        : await LaunchAsync(launcher, engine, sessionId, profileDir, headless, ct);
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("exited while starting", StringComparison.Ordinal))
                {
                    // Chromium refused to start because a live window still holds this profile. Attaching to it is
                    // the only correct answer: never report a second window as the way out.
                    session = await TryAttachProfileAsync(profileDir, sessionId, workspaceId, ct);
                    if (session is null)
                        throw new InvalidOperationException(
                            $"{ex.Message} Open windows in this data dir: {BrowserWindows.Describe(Windows(), sessionId, DateTimeOffset.UtcNow)}", ex);
                }
                if (handle is not null)
                {
                    session = await StartSessionAsync(handle, sessionId, workspaceId);
                    // Only a window Sofia started itself can be re-attached (it has a CDP debug port).
                    BrowserInstanceStore.Write(profileDir, new BrowserInstance
                    {
                        Engine = handle.EngineId,
                        Executable = handle.EnginePath,
                        Pid = handle.Process?.Id ?? 0,
                        Port = handle.Port,
                        SessionId = sessionId,
                        StartedAt = DateTimeOffset.UtcNow,
                    });
                    // A new window opened while others are live is exactly the "why did it open another one"
                    // situation: tell the agent, on its next result, that the window can be claimed instead.
                    var others = Windows().Where(window => window.Live && window.SessionId != sessionId).ToList();
                    if (others.Count > 0)
                        session.Note("Opened a new window, but other Sofia windows are already open (" +
                                     string.Join(", ", others.Select(window => $"{window.SessionId}: {window.Engine}{(window.Busy ? ", in use" : ", idle")}")) +
                                     "). Use the windows action to inspect them and attach (target session:<id>) to take one over instead of keeping a second window.");
                }
            }

            if (session is null) throw new InvalidOperationException("The browser window could not be opened.");
            if (!_sessions.TryAdd(sessionId, session))
            {
                await session.DisposeAsync();
                return _sessions[sessionId];
            }
            session.Publish(open: true);
            return session;
        }
        finally
        {
            _launch.Release();
        }
    }

    /// <summary>Tracks a fresh handle and starts its session, disposing the window when the start fails.</summary>
    private async Task<BrowserSession> StartSessionAsync(BrowserHandle handle, string sessionId, string? workspaceId)
    {
        var session = Track(new BrowserSession(handle, sessionId, workspaceId, bus, log));
        try
        {
            await session.StartAsync();
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Connects to a window that still holds <paramref name="profileDir"/>, whatever its record says: this is the
    /// recovery path for a lost <c>instance.json</c> and for a launch that found its own profile locked.
    /// </summary>
    private async Task<BrowserSession?> TryAttachProfileAsync(string profileDir, string sessionId, string? workspaceId, CancellationToken ct)
    {
        if (BrowserInstanceStore.ReadDebugPort(profileDir) is not { } port) return null;
        if (!BrowserInstanceStore.IsDevToolsEndpoint(port)) return null;
        var instance = BrowserInstanceStore.Read(profileDir) ?? new BrowserInstance
        {
            Engine = Path.GetFileName(profileDir),
            Port = port,
            SessionId = sessionId,
        };
        instance = instance with { Port = port, SessionId = sessionId };
        var engine = BrowserCatalog.Detect().FirstOrDefault(e => e.Id == instance.Engine)
                     ?? new BrowserEngine(instance.Engine, BrowserEngine.ChromiumKind, instance.Executable);
        try
        {
            var launcher = await GetLauncherAsync();
            var handle = await launcher.AttachChromiumAsync(engine, instance, profileDir, ct);
            var session = await StartSessionAsync(handle, sessionId, workspaceId);
            log.LogInformation("Re-attached the {Engine} window of session {Session} through its profile", engine.Id, sessionId);
            return session;
        }
        catch (Exception ex) when (ex is PlaywrightException or InvalidOperationException or TimeoutException)
        {
            log.LogWarning("Could not attach to the window holding {Profile}: {Error}", profileDir, Text.FirstLine(ex.Message, 200));
            return null;
        }
    }

    /// <summary>
    /// Launches the engine, retrying once when Chromium exits during startup. A browser started right after another
    /// one on the same profile was closing hands its command line to the dying instance and exits immediately, which
    /// is exactly the "reopen after the user closed the window" path; one short retry makes it reliable.
    /// </summary>
    private async Task<BrowserHandle> LaunchAsync(BrowserLauncher launcher, BrowserEngine engine, string sessionId, string profileDir, bool headless, CancellationToken ct)
    {
        try
        {
            return await launcher.LaunchAsync(engine, sessionId, profileDir, headless, ct);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("exited while starting", StringComparison.Ordinal))
        {
            log.LogInformation("The {Engine} window exited while starting; retrying once (profile hand-off)", engine.Id);
            await Task.Delay(700, ct);
            return await launcher.LaunchAsync(engine, sessionId, profileDir, headless, ct);
        }
    }

    /// <summary>Closes the conversation's window (and disconnects from it).</summary>
    public async Task CloseAsync(string sessionId)
    {
        if (!_sessions.TryRemove(sessionId, out var session)) return;
        session.Publish(open: false);
        await session.DisposeAsync();
    }

    /// <summary>Closes the window of a deleted conversation and removes its profile directories.</summary>
    public async Task ForgetAsync(string sessionId)
    {
        await CloseAsync(sessionId);
        foreach (var (profileDir, instance) in BrowserInstanceStore.Enumerate(BrowsersRoot))
        {
            if (instance.SessionId != sessionId) continue;
            BrowserInstanceStore.Kill(instance, BrowserInstanceStore.ExecutableOfPid);
            BrowserInstanceStore.Delete(profileDir);
        }
        var sessionDir = Path.Combine(BrowsersRoot, sessionId);
        if (!Directory.Exists(sessionDir)) return;
        // Chrome releases its profile locks a moment after the process exits.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(sessionDir, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(200);
            }
        }
        log.LogDebug("Could not delete the browser profiles of session {Session}", sessionId);
    }

    /// <summary>
    /// Removes the profile directories that nobody will use again: those whose conversation no longer exists (a
    /// directory deleted while the server was down, a leftover probe dir) and those unused for
    /// <see cref="SofiaOptions.BrowserProfileDays"/> days. A directory a live window holds is never touched, and the
    /// sweep is skipped entirely when the conversation list cannot be read (every directory would look orphaned).
    /// </summary>
    /// <param name="sessions">
    /// Conversations known to exist; null reads them from the store, which is what the periodic sweep does.
    /// </param>
    public async Task<BrowserProfileSweepResult> SweepProfilesAsync(IReadOnlySet<string>? sessions = null, CancellationToken ct = default)
    {
        var days = options.BrowserProfileDays;
        if (days <= 0) return BrowserProfileSweepResult.Nothing;
        if (sessions is null)
        {
            try
            {
                sessions = db.Sessions.FindAll().Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            }
            catch (Exception ex)
            {
                // Fail closed: without the conversation list every profile looks orphaned.
                log.LogWarning(ex, "Skipped the browser profile sweep: the conversation list could not be read");
                return BrowserProfileSweepResult.Nothing;
            }
        }

        var known = sessions;
        var tracked = _sessions.Keys.ToHashSet(StringComparer.Ordinal);
        var root = BrowsersRoot;
        var retention = TimeSpan.FromDays(days);
        var result = await Task.Run(() => BrowserProfileSweep.Sweep(
            root,
            retention,
            key => known.Contains(key),
            key => tracked.Contains(key) || BrowserProfileSweep.IsLiveWindowHeld(Path.Combine(root, key))), ct);

        if (result.Deleted.Count > 0)
            log.LogInformation("Removed {Count} idle browser profiles ({Size}), kept {Live} live and {Recent} recent",
                result.Deleted.Count, Text.HumanSize(result.FreedBytes), result.KeptLive, result.KeptRecent);
        foreach (var key in result.Failed)
            log.LogDebug("Could not delete the browser profile of {Key}; the next sweep retries it", key);
        return result;
    }

    /// <summary>
    /// Startup reconciliation: re-attach windows the user still has open, kill the ones whose conversation is gone
    /// (verifying the pid first) and forget records that point at nothing.
    /// </summary>
    public async Task<BrowserReconcileResult?> ReconcileAsync(CancellationToken ct)
    {
        List<Session> sessions;
        try
        {
            sessions = [.. db.Sessions.FindAll()];
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Could not read sessions to reconcile browser windows");
            return null;
        }
        var live = sessions.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var result = BrowserInstanceStore.Reconcile(BrowsersRoot, live);
        foreach (var killed in result.Killed)
            log.LogInformation("Killed the orphaned {Engine} window (pid {Pid}) of deleted session {Session}", killed.Engine, killed.Pid, killed.SessionId);
        foreach (var attach in result.Attach)
        {
            if (_sessions.ContainsKey(attach.SessionId)) continue;
            var workspaceId = sessions.FirstOrDefault(s => s.Id == attach.SessionId)?.WorkspaceId;
            try
            {
                await EnsureAsync(attach.SessionId, workspaceId, attach.Engine, ct);
                log.LogInformation("Re-attached the {Engine} window of session {Session}", attach.Engine, attach.SessionId);
            }
            catch (Exception ex) when (ex is PlaywrightException or InvalidOperationException or TimeoutException)
            {
                log.LogWarning("Could not re-attach the {Engine} window of session {Session}: {Error}", attach.Engine, attach.SessionId, Text.FirstLine(ex.Message, 200));
            }
        }
        // Reattached windows are tracked now, so a profile that is still in use survives the sweep below.
        await SweepProfilesAsync(live, ct);
        return result;
    }

    private BrowserSession Track(BrowserSession session)
    {
        session.Closed += OnSessionClosed;
        return session;
    }

    private void OnSessionClosed(BrowserSession session)
    {
        session.Closed -= OnSessionClosed;
        _sessions.TryRemove(session.Id, out _);
    }

    /// <summary>Connects to a window recorded for this conversation that is still running (server restart).</summary>
    private async Task<BrowserSession?> TryAttachAsync(string sessionId, string? workspaceId, CancellationToken ct)
    {
        foreach (var (profileDir, instance) in BrowserInstanceStore.Enumerate(BrowsersRoot))
        {
            if (instance.SessionId != sessionId || instance.Port <= 0) continue;
            if (!BrowserInstanceStore.IsListening(instance.Port)) continue;
            if (instance.Engine == "firefox")
            {
                // Firefox is launched by Playwright, so it cannot outlive the server; the record is stale.
                BrowserInstanceStore.Delete(profileDir);
                continue;
            }
            var launcher = await GetLauncherAsync();
            var engine = new BrowserEngine(instance.Engine, BrowserEngine.ChromiumKind, instance.Executable);
            try
            {
                var session = await StartSessionAsync(handle: await launcher.AttachChromiumAsync(engine, instance, profileDir, ct),
                    sessionId, workspaceId);
                log.LogInformation("Re-attached the {Engine} window of session {Session}", instance.Engine, sessionId);
                return session;
            }
            catch (Exception ex) when (ex is PlaywrightException or InvalidOperationException or TimeoutException)
            {
                log.LogWarning("Could not attach to the recorded {Engine} window (pid {Pid}): {Error}", instance.Engine, instance.Pid, Text.FirstLine(ex.Message, 200));
                // Never kill a window that still answers on its port: a transient CDP failure is not a closed
                // window, and killing it is exactly how the agent used to lose control of it. Only a record that
                // points at nothing is dropped, so a fresh window may reuse the profile.
                if (!BrowserInstanceStore.IsListening(instance.Port))
                {
                    BrowserInstanceStore.Kill(instance, BrowserInstanceStore.ExecutableOfPid);
                    BrowserInstanceStore.Delete(profileDir);
                }
            }
        }
        return null;
    }

    /// <summary>Windows path comparison (case-insensitive on Windows and macOS).</summary>
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private string ProfileDir(string sessionId, string engineId) =>
        Path.Combine(BrowsersRoot, SafeSegment(sessionId), SafeSegment(engineId));

    /// <summary>Ids come from the database, but a profile path is still built from them: keep it one segment.</summary>
    private static string SafeSegment(string value)
    {
        var cleaned = new string(value.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        return cleaned.Length > 0 ? cleaned : "session";
    }

    private async Task<BrowserLauncher> GetLauncherAsync()
    {
        _playwright ??= await Playwright.CreateAsync();
        return _launcher ??= new BrowserLauncher(_playwright, log);
    }

    public async ValueTask DisposeAsync()
    {
        // A graceful shutdown leaves windowed browsers open (the user may still be using them); the next run
        // re-attaches through instance.json. Headless ones are killed — nobody can close a windowless browser.
        foreach (var id in _sessions.Keys.ToList())
        {
            if (!_sessions.TryRemove(id, out var session)) continue;
            try
            {
                await session.DetachAsync();
            }
            catch (Exception ex) when (ex is PlaywrightException or InvalidOperationException)
            {
                log.LogDebug("Could not detach the browser of session {Session}: {Error}", id, Text.FirstLine(ex.Message, 120));
            }
        }
        _playwright?.Dispose();
        _launch.Dispose();
    }
}

/// <summary>Closes a conversation's browser (and drops its profile) together with the conversation.</summary>
public sealed class BrowserCleanupHandler(BrowserService browser) : IEventHandler
{
    public Task HandleAsync(SofiaEvent e, CancellationToken ct) =>
        e.Type == EventTypes.SessionDeleted && e.SessionId is not null ? browser.ForgetAsync(e.SessionId) : Task.CompletedTask;
}

/// <summary>
/// Re-attaches (or reaps) the browser windows left over from a previous server run and keeps the profile directory in
/// check: the first sweep runs right after reconciliation, then every few hours, because a long-lived server would
/// otherwise only reap profiles when a conversation is deleted.
/// </summary>
public sealed class BrowserStartupService(BrowserService browser, ILogger<BrowserStartupService> log) : BackgroundService
{
    /// <summary>A profile is a user data dir, so the sweep is cheap (a handful of stats) but never urgent.</summary>
    private static readonly TimeSpan SweepInterval = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the server finish starting: this must never delay the first request.
        await Task.Yield();
        try
        {
            // Reconciliation ends with the first profile sweep.
            await browser.ReconcileAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Could not reconcile the browser windows left by the previous run");
        }

        using var timer = new PeriodicTimer(SweepInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await browser.SweepProfilesAsync(ct: stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning(ex, "Could not reap the idle browser profiles");
                }
            }
        }
        catch (OperationCanceledException)
        {
            /* shutting down */
        }
    }
}
