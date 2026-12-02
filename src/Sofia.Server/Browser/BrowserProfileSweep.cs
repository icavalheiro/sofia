namespace Sofia.Server.Browser;

/// <summary>What one profile sweep did: which directories went away, which were kept and why, and how much it freed.</summary>
public sealed record BrowserProfileSweepResult(
    IReadOnlyList<string> Deleted,
    IReadOnlyList<string> Failed,
    int KeptLive,
    int KeptRecent,
    long FreedBytes)
{
    public static readonly BrowserProfileSweepResult Nothing = new([], [], 0, 0, 0);
}

/// <summary>
/// Reaps browser profile directories that nobody will ever use again. A profile is a full Chrome/Firefox user data
/// dir under <c>&lt;dataDir&gt;/browsers/&lt;sessionId&gt;/&lt;engine&gt;</c>, so each one costs hundreds of megabytes
/// (cache, shader caches, Chrome's own model downloads); a conversation only removes its own profile when it is
/// deleted, which leaves everything from before that path existed — and any directory that never belonged to a
/// conversation — on disk forever.
/// <para>
/// The unit is the first-level directory <c>browsers/&lt;key&gt;</c>, removed recursively, exactly like
/// <c>BrowserService.ForgetAsync</c> removes a deleted conversation's profiles. Every decision comes from an injected
/// function (is there still a conversation? is a window holding it?), so the sweep is a pure function over the
/// directory layout and can be tested without a browser.
/// </para>
/// </summary>
public static class BrowserProfileSweep
{
    /// <summary>Profiles unused for this long are removed; overridable through <c>Sofia:BrowserProfileDays</c>.</summary>
    public const int DefaultRetentionDays = 7;

    /// <summary>Chrome releases the profile locks a moment after the process exits (same budget as <c>ForgetAsync</c>).</summary>
    private const int DeleteAttempts = 5;

    private const int DeleteRetryMs = 200;

    /// <summary>
    /// Files the engines rewrite while somebody is browsing, relative to a profile directory or to its engine
    /// directory. They date the last real use: a directory mtime alone is not touched by a long browsing session.
    /// </summary>
    private static readonly string[] HotFiles =
    [
        "instance.json",
        "DevToolsActivePort",
        "Local State",
        "Default/History",
        "Default/Network/Cookies",
        "Default/Cookies",
        "Default/Preferences",
        "Default/Current Session",
        "Default/Current Tabs",
        // Firefox (Playwright's persistent context).
        "cookies.sqlite",
        "places.sqlite",
        "prefs.js",
        "sessionstore.jsonlz4",
    ];

    /// <summary>
    /// Last use of one <c>browsers/&lt;key&gt;</c> directory: the newest hot file (or directory write time) in each
    /// child — the engine levels of a Sofia profile, or the browser's own top-level folders when the directory is a raw
    /// user data dir such as a probe leftover.
    /// <para>
    /// The conversation directory's own write time is deliberately not part of it when the directory has children:
    /// startup reconciliation deletes a dead <c>instance.json</c> on every sweep, which bumps that write time and
    /// would make a profile nobody touched for a month look freshly used.
    /// </para>
    /// </summary>
    public static DateTimeOffset LastUsedUtc(string sessionDir)
    {
        var children = SafeDirectories(sessionDir);
        DateTime newest;
        if (children.Count == 0)
        {
            newest = HotNewest(sessionDir);
        }
        else
        {
            newest = DateTime.MinValue;
            foreach (var child in children) newest = Max(newest, HotNewest(child));
            // No child carries a usable time (an empty tree): the directory itself is the only signal left.
            if (newest == DateTime.MinValue) newest = Best(Directory.GetLastWriteTimeUtc, sessionDir);
        }
        return new DateTimeOffset(newest, TimeSpan.Zero);
    }

    /// <summary>
    /// Newest hot file in <paramref name="directory"/>. The directory's own write time is only the fallback for a
    /// layout that holds none of them: every engine rewrites at least one hot file, and directory write times move for
    /// reasons that have nothing to do with browsing (a pruned <c>instance.json</c>, an added engine).
    /// </summary>
    private static DateTime HotNewest(string directory)
    {
        var newest = DateTime.MinValue;
        foreach (var hot in HotFiles)
        {
            newest = Max(newest, Best(File.GetLastWriteTimeUtc, Path.Combine(directory, hot)));
            newest = Max(newest, Best(File.GetLastWriteTimeUtc, Path.Combine(directory, "Default", hot)));
        }
        return newest == DateTime.MinValue ? Best(Directory.GetLastWriteTimeUtc, directory) : newest;
    }

    /// <summary>
    /// True when a window still holds <paramref name="sessionDir"/>: a recorded pid that is still running, or a
    /// recorded DevTools port that still answers. A window left over from a previous server run counts — deleting the
    /// files under a live Chrome is exactly what must never happen.
    /// </summary>
    /// <param name="executableOfPid">Executable behind a live pid (defaults to the store's probe).</param>
    /// <param name="isListening">Whether anything accepts connections on a port (defaults to the store's probe).</param>
    /// <param name="isDevTools">Whether a port answers as a Chromium DevTools endpoint.</param>
    public static bool IsLiveWindowHeld(
        string sessionDir,
        Func<int, string?>? executableOfPid = null,
        Func<int, bool>? isListening = null,
        Func<int, bool>? isDevTools = null)
    {
        var live = new LiveProbe(
            executableOfPid ?? BrowserInstanceStore.ExecutableOfPid,
            isListening ?? BrowserInstanceStore.IsListening,
            isDevTools ?? BrowserInstanceStore.IsDevToolsEndpoint);
        if (HeldBy(sessionDir, live)) return true;
        foreach (var engine in SafeDirectories(sessionDir))
            if (HeldBy(engine, live)) return true;
        return false;
    }

    /// <summary>How each directory is probed; injected so the decision can be tested without a browser or a socket.</summary>
    private sealed record LiveProbe(Func<int, string?> ExecutableOfPid, Func<int, bool> IsListening, Func<int, bool> IsDevTools);

    /// <summary>A directory is held when its record names a live pid or a DevTools port that still answers.</summary>
    private static bool HeldBy(string profileDir, LiveProbe live)
    {
        if (BrowserInstanceStore.Read(profileDir) is { } instance)
        {
            if (instance.Port > 0 && live.IsListening(instance.Port)) return true;
            // A recycled pid must not keep a dead profile alive: only trust it while it runs the same executable.
            if (instance.Pid > 0 && live.ExecutableOfPid(instance.Pid) is { } current
                && (instance.Executable.Length == 0 || SamePath(current, instance.Executable)))
                return true;
        }
        return BrowserInstanceStore.ReadDebugPort(profileDir) is { } port && live.IsDevTools(port);
    }

    /// <summary>
    /// Removes the profile directories under <paramref name="browsersRoot"/> that no conversation will use again.
    /// <paramref name="isSession"/> answers "does this conversation still exist?" (a key that is not a conversation
    /// at all — a leftover probe directory — is deleted whatever its age), <paramref name="isLive"/> answers "is a
    /// window still holding it?" (never deleted), and a positive <paramref name="retention"/> keeps anything used
    /// more recently than that. A retention of zero or less leaves everything alone.
    /// </summary>
    public static BrowserProfileSweepResult Sweep(
        string browsersRoot,
        TimeSpan retention,
        Func<string, bool> isSession,
        Func<string, bool> isLive,
        DateTimeOffset? now = null)
    {
        if (retention <= TimeSpan.Zero) return BrowserProfileSweepResult.Nothing;
        var deleted = new List<string>();
        var failed = new List<string>();
        var keptLive = 0;
        var keptRecent = 0;
        long freed = 0;
        var at = now ?? DateTimeOffset.UtcNow;

        foreach (var sessionDir in SafeDirectories(browsersRoot))
        {
            var key = Path.GetFileName(sessionDir);
            if (key.Length == 0) continue;
            if (Safe(isLive, key)) { keptLive++; continue; }
            if (Safe(isSession, key) && at - LastUsedUtc(sessionDir) < retention) { keptRecent++; continue; }
            var size = SizeOf(sessionDir);
            if (TryDeleteDirectory(sessionDir)) { freed += size; deleted.Add(key); }
            else failed.Add(key);
        }
        return new BrowserProfileSweepResult(deleted, failed, keptLive, keptRecent, freed);
    }

    /// <summary>Bytes under <paramref name="directory"/>; unreadable entries are skipped instead of aborting.</summary>
    public static long SizeOf(string directory)
    {
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return total;
    }

    /// <summary>Deletes <paramref name="directory"/> recursively, retrying while the browser releases its locks.</summary>
    public static bool TryDeleteDirectory(string directory)
    {
        for (var attempt = 0; attempt < DeleteAttempts; attempt++)
        {
            try
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == DeleteAttempts - 1) return false;
                Thread.Sleep(DeleteRetryMs);
            }
        }
        return false;
    }

    private static IReadOnlyList<string> SafeDirectories(string directory)
    {
        try { return [.. Directory.EnumerateDirectories(directory)]; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return []; }
    }

    /// <summary>A failing predicate keeps the directory: the sweep must never delete on missing information.</summary>
    private static bool Safe(Func<string, bool> predicate, string key)
    {
        try { return predicate(key); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return true; }
    }

    private static DateTime Best(Func<string, DateTime> read, string path)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return DateTime.MinValue;
            return read(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return DateTime.MinValue; }
    }

    private static DateTime Max(DateTime left, DateTime right) => right > left ? right : left;

    private static bool SamePath(string left, string right)
    {
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }
}
