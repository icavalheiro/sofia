using System.Text.Json.Nodes;
using Sofia.Server.Agent;
using Sofia.Server.Browser;
using Sofia.Server.Tools;

namespace Sofia.Server.Tests;

/// <summary>
/// The profile directory has to be enough to find a live window again: Chromium records its debug port in
/// <c>DevToolsActivePort</c>, which is what makes re-attaching possible after an <c>instance.json</c> is lost.
/// </summary>
public class BrowserInstanceDiscoveryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sofia-discovery").FullName;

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

    private string Profile(string session, string engine)
    {
        var dir = Path.Combine(_root, session, engine);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void Reads_the_port_chromium_wrote_into_the_profile()
    {
        var dir = Profile("ses_a", "chrome");
        File.WriteAllLines(Path.Combine(dir, BrowserInstanceStore.DebugPortFileName),
            ["45231", "/devtools/browser/6bf782e1-a5d7-4248-9cef-a3ab72cd55d8"]);

        Assert.Equal(45231, BrowserInstanceStore.ReadDebugPort(dir));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-port")]
    [InlineData("70000")]
    [InlineData("0")]
    public void Ignores_a_missing_or_broken_debug_port_file(string first)
    {
        var dir = Profile("ses_b", "chrome");
        File.WriteAllText(Path.Combine(dir, BrowserInstanceStore.DebugPortFileName), first + "\n/devtools/browser/x");

        Assert.Null(BrowserInstanceStore.ReadDebugPort(dir));
        Assert.True(BrowserInstanceStore.ReadDebugPort(Profile("ses_c", "chrome")) is null);
    }

    /// <summary>
    /// The window survived a lost record: the conversation and engine come from the directory layout, the port from
    /// Chromium itself, and no pid is guessed (an unknown pid must never be killed).
    /// </summary>
    [Fact]
    public void Discovers_a_window_from_its_profile_when_the_record_is_gone()
    {
        var dir = Profile("ses_lost", "edge");
        File.WriteAllLines(Path.Combine(dir, BrowserInstanceStore.DebugPortFileName), ["39999", "/devtools/browser/abc"]);

        var found = Assert.Single(BrowserInstanceStore.Enumerate(_root));

        Assert.Equal(dir, found.ProfileDir);
        Assert.Equal("ses_lost", found.Instance.SessionId);
        Assert.Equal("edge", found.Instance.Engine);
        Assert.Equal(39999, found.Instance.Port);
        Assert.Equal(0, found.Instance.Pid);
        Assert.Equal("", found.Instance.Executable);
    }

    /// <summary>A record wins over an old debug port: it carries the pid and executable used to verify a kill.</summary>
    [Fact]
    public void A_record_is_listed_once_and_a_live_debug_port_still_counts()
    {
        var dir = Profile("ses_both", "chrome");
        BrowserInstanceStore.Write(dir, new BrowserInstance
        {
            Engine = "chrome",
            Executable = @"C:\chrome.exe",
            Pid = 1234,
            Port = 41234,
            SessionId = "ses_both",
        });
        File.WriteAllLines(Path.Combine(dir, BrowserInstanceStore.DebugPortFileName), ["41234", "/devtools/browser/abc"]);

        var found = Assert.Single(BrowserInstanceStore.Enumerate(_root));

        Assert.Equal(1234, found.Instance.Pid);
        Assert.Equal("chrome", found.Instance.Engine);
    }

    /// <summary>
    /// A disconnecting browser is not a closed window: the record survives while something still answers on its
    /// port, so the next call can re-attach instead of opening a second window.
    /// </summary>
    [Fact]
    public void A_record_for_a_dead_port_is_dropped_but_a_foreign_one_is_left_alone()
    {
        var dead = Profile("ses_dead", "chrome");
        BrowserInstanceStore.Write(dead, new BrowserInstance { Engine = "chrome", Pid = 10, Port = 1, SessionId = "ses_dead" });

        BrowserInstanceStore.DeleteIfDead(dead, pid: 10);

        Assert.Null(BrowserInstanceStore.Read(dead));

        var foreign = Profile("ses_foreign", "chrome");
        BrowserInstanceStore.Write(foreign, new BrowserInstance { Engine = "chrome", Pid = 99, Port = 1, SessionId = "ses_foreign" });

        // Another process wrote this record (a reopened window on the same profile): never delete it.
        BrowserInstanceStore.DeleteIfDead(foreign, pid: 10);

        Assert.NotNull(BrowserInstanceStore.Read(foreign));
    }
}

/// <summary>Taking a window from another conversation: what may be claimed, and what the agent asked for.</summary>
public class BrowserWindowClaimTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);

    private static BrowserWindowInfo Window(TimeSpan? usedAgo = null, bool busy = false, bool live = true) => new()
    {
        SessionId = "ses_owner",
        Engine = "chrome",
        Port = 4242,
        Pid = 99,
        Live = live,
        Busy = busy,
        ProfileDir = "/profiles/ses_owner/chrome",
        StartedAt = Now.AddHours(-1),
        LastUsedAt = Now - (usedAgo ?? TimeSpan.FromMinutes(5)),
        Url = "https://example.test/",
        Title = "Example",
    };

    [Fact]
    public void An_idle_window_of_a_live_conversation_can_be_claimed()
    {
        Assert.True(BrowserWindows.CanTakeOver(Window(), ownerExists: true, Now, out var refusal));
        Assert.Null(refusal);
    }

    [Fact]
    public void A_window_being_driven_right_now_is_refused()
    {
        Assert.False(BrowserWindows.CanTakeOver(Window(busy: true), ownerExists: true, Now, out var refusal));
        Assert.Contains("driving that window right now", refusal);
    }

    [Fact]
    public void A_window_used_moments_ago_is_refused_until_the_grace_passes()
    {
        Assert.False(BrowserWindows.CanTakeOver(Window(usedAgo: TimeSpan.FromSeconds(2)), ownerExists: true, Now, out var refusal));
        Assert.Contains("used that window 2s ago", refusal);

        Assert.True(BrowserWindows.CanTakeOver(Window(usedAgo: BrowserWindows.ClaimGrace), ownerExists: true, Now, out _));
    }

    /// <summary>The conversation was deleted: nobody can be driving the window, so it is adopted.</summary>
    [Fact]
    public void An_orphan_window_is_adopted_even_if_it_was_used_recently()
    {
        Assert.True(BrowserWindows.CanTakeOver(Window(usedAgo: TimeSpan.Zero, busy: false), ownerExists: false, Now, out _));
    }

    /// <summary>
    /// A claim must never wait on a window another call is driving, whatever the conversation table says: the
    /// window's own gate would block the claim and both conversations would hang.
    /// </summary>
    [Fact]
    public void A_busy_orphan_window_is_refused_too()
    {
        Assert.False(BrowserWindows.CanTakeOver(Window(usedAgo: TimeSpan.FromMinutes(5), busy: true), ownerExists: false, Now, out var refusal));
        Assert.Contains("driving that window right now", refusal);
    }

    [Fact]
    public void A_closed_window_cannot_be_claimed()
    {
        Assert.False(BrowserWindows.CanTakeOver(Window(live: false), ownerExists: true, Now, out var refusal));
        Assert.Contains("not running", refusal);
    }

    [Theory]
    [InlineData(null, BrowserTargetKind.Latest, null, 0)]
    [InlineData("", BrowserTargetKind.Latest, null, 0)]
    [InlineData("latest", BrowserTargetKind.Latest, null, 0)]
    [InlineData("auto", BrowserTargetKind.Latest, null, 0)]
    [InlineData("session:ses_abc", BrowserTargetKind.Session, "ses_abc", 0)]
    [InlineData("conversation:ses_abc", BrowserTargetKind.Session, "ses_abc", 0)]
    [InlineData("ses_abc", BrowserTargetKind.Session, "ses_abc", 0)]
    [InlineData("port:9222", BrowserTargetKind.Port, null, 9222)]
    [InlineData("9222", BrowserTargetKind.Port, null, 9222)]
    public void Parses_attach_targets(string? target, BrowserTargetKind kind, string? sessionId, int port)
    {
        var parsed = BrowserWindows.ParseTarget(target);

        Assert.Equal(kind, parsed.Kind);
        Assert.Equal(sessionId, parsed.SessionId);
        Assert.Equal(port, parsed.Port);
    }

    [Theory]
    [InlineData("whatever")]
    [InlineData("port:")]
    [InlineData("port:99999")]
    [InlineData("session:")]
    public void Rejects_an_unusable_target(string target) =>
        Assert.Throws<ArgumentException>(() => BrowserWindows.ParseTarget(target));

    [Fact]
    public void Describes_windows_with_their_owner_and_state()
    {
        var text = BrowserWindows.Describe([Window(busy: true), Window(live: false)], "ses_me", Now);

        Assert.Contains("2 browser window(s)", text);
        Assert.Contains("ses_owner · chrome · port 4242 · in use", text);
        Assert.Contains("closed", text);
        Assert.Contains("\"Example\"", text);
    }
}

/// <summary>
/// The permission wiring of the <c>upload</c> action: the browser is free inside the workspace, but a file from
/// outside it needs a card — the browser must never become a silent way to send any local file to a website.
/// </summary>
public class BrowserUploadPermissionTests : IDisposable
{
    private readonly string _workspace = Directory.CreateTempSubdirectory("sofia-ws").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_workspace, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A temp dir left behind is harmless.
        }
    }

    private sealed class BrowserLike(string name, ToolKind kind) : ITool
    {
        public string Name => name;
        public string Description => "";
        public JsonObject Parameters => new();
        public ToolKind Kind => kind;
        public string Summarize(JsonObject args) => "";
        public Task<ToolResult> ExecuteAsync(ToolContext ctx, JsonObject args, CancellationToken ct) => Task.FromResult(ToolResult.Ok(""));
    }

    private static JsonObject Args(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public void An_upload_inside_the_workspace_stays_inside_it()
    {
        var tool = new BrowserLike("browser", ToolKind.Browser);
        var args = Args("""{ "action": "upload", "files": ["report.txt"] }""");

        Assert.Equal(["report.txt"], SessionRun.TouchedPathArgs(tool, args));
        Assert.False(SessionRun.LeavesWorkspace(tool, args, _workspace, _workspace));
    }

    [Fact]
    public void An_upload_from_outside_the_workspace_leaves_it()
    {
        var tool = new BrowserLike("browser", ToolKind.Browser);
        var outside = Path.Combine(Path.GetTempPath(), "outside-secret.txt");
        var args = new JsonObject
        {
            ["action"] = "upload",
            ["files"] = new JsonArray("report.txt", outside),
        };

        Assert.Equal(2, SessionRun.TouchedPathArgs(tool, args).Count);
        Assert.True(SessionRun.LeavesWorkspace(tool, args, _workspace, _workspace));
    }

    [Fact]
    public void Every_other_browser_action_is_still_free()
    {
        var tool = new BrowserLike("browser", ToolKind.Browser);
        var args = Args("""{ "action": "click", "ref": "e3" }""");

        Assert.Empty(SessionRun.TouchedPathArgs(tool, args));
        Assert.False(SessionRun.LeavesWorkspace(tool, args, _workspace, _workspace));
    }
}

/// <summary>
/// The click actionability fallback: Playwright names why a click cannot proceed, and only two of those reasons are
/// obstacles to work around ("covered" is clicked on the element itself, "not stable" is retried as a forced pointer
/// click); a disabled or hidden element is the page's answer, not something to force past.
/// </summary>
public class BrowserClickClassifierTests
{
    [Theory]
    [InlineData("locator.click: Timeout 15000ms exceeded.\nCall log:\n  - element intercepts pointer events",
        BrowserTool.ClickBlock.Covered)]
    [InlineData("locator.click: Timeout 15000ms exceeded.\n  - element is not stable", BrowserTool.ClickBlock.Unstable)]
    [InlineData("locator.click: Timeout 15000ms exceeded.\n  - element is not enabled", BrowserTool.ClickBlock.Disabled)]
    [InlineData("locator.click: Timeout 15000ms exceeded.\n  - element is not visible", BrowserTool.ClickBlock.Invisible)]
    [InlineData("locator.click: Timeout 15000ms exceeded.\n  - element is outside of the viewport",
        BrowserTool.ClickBlock.OutsideViewport)]
    [InlineData("locator.click: Timeout 15000ms exceeded.\n  - waiting for locator(...)", BrowserTool.ClickBlock.Unknown)]
    [InlineData("", BrowserTool.ClickBlock.Unknown)]
    public void Classifies_playwright_actionability_messages(string message, BrowserTool.ClickBlock expected) =>
        Assert.Equal(expected, BrowserTool.ClassifyClickBlock(message));

    [Fact]
    public void Ignores_case() =>
        Assert.Equal(BrowserTool.ClickBlock.Covered, BrowserTool.ClassifyClickBlock("ELEMENT INTERCEPTS POINTER EVENTS"));
}

/// <summary>What the <c>upload</c> action accepts, checked before a page or a browser is touched.</summary>
public class BrowserUploadTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sofia-upload").FullName;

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

    private string File(string name, int bytes = 16)
    {
        var path = Path.Combine(_root, name);
        System.IO.File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }

    [Fact]
    public void Reads_the_files_argument_as_an_array_or_a_single_path()
    {
        var array = (JsonObject)JsonNode.Parse("""{ "files": ["a.txt", " b.txt "] }""")!;
        Assert.Equal(["a.txt", "b.txt"], BrowserUploads.Paths(array));

        var single = (JsonObject)JsonNode.Parse("""{ "files": "only.txt" }""")!;
        Assert.Equal(["only.txt"], BrowserUploads.Paths(single));

        var none = (JsonObject)JsonNode.Parse("""{ "ref": "e3" }""")!;
        Assert.Empty(BrowserUploads.Paths(none));
    }

    [Fact]
    public void Resolves_relative_paths_against_the_workspace_cwd()
    {
        File("logo.png");

        var files = BrowserUploads.Validate(["logo.png"], _root);

        var file = Assert.Single(files);
        Assert.Equal(Path.Combine(_root, "logo.png"), file.Path);
        Assert.Equal("logo.png", file.Name);
        Assert.Equal(16, file.Size);
        Assert.Equal("image/png", file.Mime);
    }

    [Theory]
    [InlineData("missing.txt", "does not exist")]
    [InlineData(".", "is a directory")]
    public void Rejects_a_path_that_is_not_a_file(string path, string expected)
    {
        var error = Assert.Throws<ArgumentException>(() => BrowserUploads.Validate([path], _root));
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void Rejects_an_empty_file_list()
    {
        var error = Assert.Throws<ArgumentException>(() => BrowserUploads.Validate([], _root));
        Assert.Contains("upload needs 'files'", error.Message);
    }

    [Fact]
    public void Rejects_more_files_than_the_limit()
    {
        var paths = Enumerable.Range(0, BrowserUploads.MaxFiles + 1).Select(i => File($"f{i}.txt")).ToList();

        var error = Assert.Throws<ArgumentException>(() => BrowserUploads.Validate(paths, _root));

        Assert.Contains($"at most {BrowserUploads.MaxFiles}", error.Message);
    }

    /// <summary>
    /// Uploading hands the browser a path, so size is not the tool's business: a 40 MB master used to be refused at
    /// 25 MB for no reason (reported 2026-11-25). The file is sparse, so the test does not write 40 MB.
    /// </summary>
    [Fact]
    public void Accepts_a_file_larger_than_the_old_limit()
    {
        var path = Path.Combine(_root, "master.zip");
        using (var stream = System.IO.File.Create(path)) stream.SetLength(40L * 1024 * 1024);

        var file = Assert.Single(BrowserUploads.Validate([path], _root));

        Assert.Equal(40L * 1024 * 1024, file.Size);
        Assert.Equal("application/zip", file.Mime);
    }

    [Theory]
    [InlineData("a.PDF", "application/pdf")]
    [InlineData("a.csv", "text/csv")]
    [InlineData("a.unknown", "application/octet-stream")]
    public void Maps_the_content_type_from_the_extension(string name, string expected) =>
        Assert.Equal(expected, BrowserUploads.MimeOf(name));
}
