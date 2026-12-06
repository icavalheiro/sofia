using Sofia.Server.Browser;

namespace Sofia.Server.Tests;

/// <summary>
/// Reaping idle browser profiles: a profile is a whole user data dir, so the sweep decides purely from the directory
/// layout and two injected answers (does the conversation still exist? is a window holding it?). These tests build
/// that layout on disk with back-dated times, so no browser is involved.
/// </summary>
public class BrowserProfileSweepTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Directory.CreateTempSubdirectory("sofia-sweep").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A temp dir left behind is harmless.
        }
    }

    /// <summary>One conversation's directory, with an engine level holding a Chrome-ish history file.</summary>
    private string Profile(string session, string engine = "chrome", bool hotFile = true)
    {
        var dir = Path.Combine(_root, session, engine);
        Directory.CreateDirectory(dir);
        if (hotFile)
        {
            var history = Path.Combine(dir, "Default");
            Directory.CreateDirectory(history);
            File.WriteAllText(Path.Combine(history, "History"), "sqlite-ish");
        }
        return dir;
    }

    /// <summary>
    /// Back-dates one conversation's whole tree (engine dirs and files included), the way an untouched profile looks
    /// on disk. The conversation directory counts too: it is the fallback when the layout holds no hot file.
    /// </summary>
    private void Age(string session, TimeSpan age)
    {
        var directory = Path.Combine(_root, session);
        var at = Now.UtcDateTime - age;
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            File.SetLastWriteTimeUtc(file, at);
        foreach (var dir in Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories))
            Directory.SetLastWriteTimeUtc(dir, at);
        Directory.SetLastWriteTimeUtc(directory, at);
    }

    private static BrowserProfileSweepResult Sweep(
        string root,
        Func<string, bool>? isSession = null,
        Func<string, bool>? isLive = null,
        double days = 7) =>
        BrowserProfileSweep.Sweep(root, TimeSpan.FromDays(days),
            isSession ?? (_ => true),
            isLive ?? (_ => false),
            Now);

    [Fact]
    public void Deletes_a_profile_unused_for_longer_than_the_retention()
    {
        var dir = Profile("ses_old");
        Age("ses_old", TimeSpan.FromDays(12));
        var bytes = BrowserProfileSweep.SizeOf(Path.Combine(_root, "ses_old"));

        var result = Sweep(_root);

        Assert.Equal(new[] { "ses_old" }, result.Deleted);
        Assert.False(Directory.Exists(dir));
        Assert.Equal(bytes, result.FreedBytes);
        Assert.True(result.FreedBytes > 0);
    }

    [Fact]
    public void Keeps_a_profile_used_within_the_retention()
    {
        var dir = Profile("ses_fresh");
        Age("ses_fresh", TimeSpan.FromDays(6));

        var result = Sweep(_root);

        Assert.Empty(result.Deleted);
        Assert.Equal(1, result.KeptRecent);
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public void Keeps_a_profile_a_live_window_holds()
    {
        var dir = Profile("ses_live");
        Age("ses_live", TimeSpan.FromDays(30));

        var result = Sweep(_root, isLive: key => key == "ses_live");

        Assert.Empty(result.Deleted);
        Assert.Equal(1, result.KeptLive);
        Assert.True(Directory.Exists(dir));
    }

    /// <summary>A conversation deleted while the server was down leaves a profile nothing can ever attach to.</summary>
    [Fact]
    public void Deletes_the_directory_of_a_conversation_that_no_longer_exists()
    {
        var dir = Profile("ses_gone");
        Age("ses_gone", TimeSpan.FromHours(1));

        var result = Sweep(_root, isSession: _ => false);

        Assert.Equal(new[] { "ses_gone" }, result.Deleted);
        Assert.False(Directory.Exists(dir));
    }

    /// <summary>The shape a probe script leaves: a raw user data dir, no engine level, no conversation.</summary>
    [Fact]
    public void Deletes_a_stray_profile_directory_with_no_engine_level()
    {
        var dir = Path.Combine(_root, "test_probe");
        var cache = Path.Combine(dir, "Default", "Cache");
        Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(cache, "data_0"), "cache");
        Age("test_probe", TimeSpan.FromHours(2));

        var result = Sweep(_root, isSession: _ => false);

        Assert.Equal(new[] { "test_probe" }, result.Deleted);
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void Falls_back_to_the_directory_time_when_the_layout_has_no_hot_file()
    {
        var old = Profile("ses_bare_old", hotFile: false);
        var fresh = Profile("ses_bare_fresh", hotFile: false);
        Age("ses_bare_old", TimeSpan.FromDays(20));
        Age("ses_bare_fresh", TimeSpan.FromDays(1));

        var result = Sweep(_root);

        Assert.Equal(new[] { "ses_bare_old" }, result.Deleted);
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(fresh));
    }

    [Fact]
    public void Last_used_follows_the_newest_hot_file_not_the_directory_time()
    {
        var dir = Profile("ses_browsed_today");
        // The directories look untouched while the browser kept writing to History.
        Age("ses_browsed_today", TimeSpan.FromDays(40));
        File.SetLastWriteTimeUtc(Path.Combine(dir, "Default", "History"), Now.UtcDateTime - TimeSpan.FromHours(3));

        var lastUsed = BrowserProfileSweep.LastUsedUtc(Path.Combine(_root, "ses_browsed_today"));

        Assert.Equal(Now - TimeSpan.FromHours(3), lastUsed);

        var result = Sweep(_root);
        Assert.Empty(result.Deleted);
        Assert.True(Directory.Exists(dir));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_non_positive_retention_disables_the_sweep(int days)
    {
        var dir = Profile("ses_ancient");
        Age("ses_ancient", TimeSpan.FromDays(400));

        var result = BrowserProfileSweep.Sweep(_root, TimeSpan.FromDays(days), _ => true, _ => false, Now);

        Assert.Empty(result.Deleted);
        Assert.True(Directory.Exists(dir));
    }

    /// <summary>
    /// Startup reconciliation deletes a dead <c>instance.json</c> on every pass, which bumps the conversation
    /// directory's write time; an idle profile must not look freshly used because of it.
    /// </summary>
    [Fact]
    public void Pruning_the_record_file_does_not_refresh_the_last_use()
    {
        var dir = Profile("ses_pruned");
        Age("ses_pruned", TimeSpan.FromDays(20));
        // The prune: the record goes away and the parent directory is touched by the deletion.
        var record = Path.Combine(dir, "instance.json");
        File.WriteAllText(record, "{}");
        File.Delete(record);
        Directory.SetLastWriteTimeUtc(Path.Combine(_root, "ses_pruned"), Now.UtcDateTime);

        var result = Sweep(_root);

        Assert.Equal(new[] { "ses_pruned" }, result.Deleted);
        Assert.False(Directory.Exists(Path.Combine(_root, "ses_pruned")));
    }

    /// <summary>A profile that is still locked by a dying browser is retried, then reported for the next sweep.</summary>
    [Fact]
    public void A_locked_directory_is_reported_and_does_not_abort_the_sweep()
    {
        var locked = Profile("ses_locked");
        var file = Directory.EnumerateFiles(locked, "*", SearchOption.AllDirectories).First();
        Profile("ses_other");
        Age("ses_locked", TimeSpan.FromDays(30));
        Age("ses_other", TimeSpan.FromDays(30));

        BrowserProfileSweepResult result;
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
            result = Sweep(_root);

        if (OperatingSystem.IsWindows())
        {
            // Windows refuses to unlink an open file; the profile stays for the next sweep.
            Assert.Equal(new[] { "ses_other" }, result.Deleted);
            Assert.Equal(new[] { "ses_locked" }, result.Failed);
            Assert.True(Directory.Exists(locked));
        }
        else
        {
            // Unix unlinks an open file: the directory goes away, the open handle keeps reading its inode, and the
            // sweep reports nothing as failed. Enumeration order is filesystem dependent, hence the sort.
            Assert.Equal(new[] { "ses_locked", "ses_other" }, result.Deleted.Order());
            Assert.Empty(result.Failed);
            Assert.False(Directory.Exists(locked));
        }
    }

    /// <summary>
    /// A window that still answers on a recorded port (or whose <c>DevToolsActivePort</c> answers) is being used:
    /// its files must not disappear.
    /// </summary>
    [Fact]
    public void A_profile_whose_recorded_port_still_answers_is_live()
    {
        Profile("ses_answering");
        BrowserInstanceStore.Write(Path.Combine(_root, "ses_answering", "chrome"),
            new BrowserInstance { Engine = "chrome", Pid = 0, Port = 41234, SessionId = "ses_answering" });
        var sessionDir = Path.Combine(_root, "ses_answering");

        Assert.True(BrowserProfileSweep.IsLiveWindowHeld(sessionDir, isListening: port => port == 41234));
        Assert.False(BrowserProfileSweep.IsLiveWindowHeld(sessionDir, isListening: _ => false, isDevTools: _ => false));
    }

    /// <summary>A lost <c>instance.json</c> is not a dead window: Chromium's own port record keeps the profile alive.</summary>
    [Fact]
    public void A_devtools_port_record_alone_holds_the_profile()
    {
        var engine = Profile("ses_port_only");
        File.WriteAllLines(Path.Combine(engine, BrowserInstanceStore.DebugPortFileName), ["45231", "/devtools/browser/x"]);

        Assert.True(BrowserProfileSweep.IsLiveWindowHeld(Path.Combine(_root, "ses_port_only"), isListening: _ => false, isDevTools: port => port == 45231));
        Assert.False(BrowserProfileSweep.IsLiveWindowHeld(Path.Combine(_root, "ses_port_only"), isListening: _ => false, isDevTools: _ => false));
    }

    [Fact]
    public void A_recorded_pid_holds_the_profile_only_while_it_runs_the_same_executable()
    {
        var dir = Path.Combine(_root, "ses_pid", "chrome");
        Directory.CreateDirectory(dir);
        BrowserInstanceStore.Write(dir,
            new BrowserInstance { Engine = "chrome", Executable = @"C:\browsers\chrome.exe", Pid = 4242, SessionId = "ses_pid" });
        var sessionDir = Path.Combine(_root, "ses_pid");

        // A recycled pid running something else must not keep a dead profile alive.
        Assert.False(BrowserProfileSweep.IsLiveWindowHeld(sessionDir, _ => @"C:\other\notepad.exe"));
        Assert.True(BrowserProfileSweep.IsLiveWindowHeld(sessionDir, _ => @"C:\browsers\chrome.exe"));
        Assert.False(BrowserProfileSweep.IsLiveWindowHeld(sessionDir, _ => null));
    }
}
