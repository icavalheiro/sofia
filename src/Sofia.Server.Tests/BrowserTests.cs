using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Sofia.Server.Browser;
using Sofia.Server.Data;
using Sofia.Server.Domain;
using Sofia.Server.Events;
using Sofia.Server.Infrastructure;
using Sofia.Server.Tools;

namespace Sofia.Server.Tests;

public class BrowserUrlTests
{
    [Theory]
    [InlineData("example.com", "https://example.com/")]
    [InlineData("https://example.com/a?b=1", "https://example.com/a?b=1")]
    [InlineData("localhost:3000/app", "http://localhost:3000/app")]
    [InlineData("127.0.0.1:5199", "http://127.0.0.1:5199/")]
    [InlineData("about:blank", "about:blank")]
    public void Normalizes_addresses(string input, string expected) =>
        Assert.Equal(expected, BrowserSession.NormalizeUrl(input));

    [Fact]
    public void Plain_text_becomes_a_search() =>
        Assert.StartsWith("https://duckduckgo.com/?q=best%20pizza", BrowserSession.NormalizeUrl("best pizza"));

    [Theory]
    [InlineData("file:///C:/secret.txt")]
    [InlineData("javascript:alert(1)")]
    [InlineData("chrome://settings")]
    [InlineData("")]
    public void Rejects_non_web_schemes(string input) =>
        Assert.Throws<ArgumentException>(() => BrowserSession.NormalizeUrl(input));
}

/// <summary>
/// Validation of the <c>viewport</c> arguments: the tool must reject half a viewport and sizes that cannot be a
/// layout, before a page is touched.
/// </summary>
public class BrowserViewportTests
{
    [Fact]
    public void Accepts_a_full_size_with_defaults()
    {
        var viewport = BrowserViewport.Validate(400, 800, mobile: false, deviceScaleFactor: 1);
        Assert.NotNull(viewport);
        Assert.Equal(400, viewport!.Width);
        Assert.Equal(800, viewport.Height);
        Assert.False(viewport.Mobile);
        Assert.Equal(1, viewport.DeviceScaleFactor);
    }

    [Fact]
    public void Accepts_mobile_and_a_fractional_device_scale_factor()
    {
        var viewport = BrowserViewport.Validate(390, 844, mobile: true, deviceScaleFactor: 1.5);
        Assert.NotNull(viewport);
        Assert.True(viewport!.Mobile);
        Assert.Equal(1.5, viewport.DeviceScaleFactor);
        Assert.Contains("mobile", viewport.Describe());
        Assert.Contains("390x844", viewport.Describe());
    }

    [Fact]
    public void No_size_means_reset()
    {
        Assert.Null(BrowserViewport.Validate(null, null, mobile: false, deviceScaleFactor: 1));
    }

    [Theory]
    [InlineData(400, null)]
    [InlineData(null, 800)]
    public void Rejects_half_a_viewport(int? width, int? height)
    {
        var error = Assert.Throws<ArgumentException>(() => BrowserViewport.Validate(width, height, false, 1));
        Assert.Contains("both", error.Message);
    }

    [Theory]
    [InlineData(199, 800)]
    [InlineData(400, 4097)]
    [InlineData(0, 0)]
    public void Rejects_sizes_outside_the_supported_range(int width, int height)
    {
        var error = Assert.Throws<ArgumentException>(() => BrowserViewport.Validate(width, height, false, 1));
        Assert.Contains("between", error.Message);
    }

    [Theory]
    [InlineData(0.05)]
    [InlineData(4.5)]
    public void Rejects_an_out_of_range_device_scale_factor(double deviceScaleFactor)
    {
        var error = Assert.Throws<ArgumentException>(() => BrowserViewport.Validate(400, 800, false, deviceScaleFactor));
        Assert.Contains("device_scale_factor", error.Message);
    }

    [Fact]
    public void Rejects_mobile_or_dsf_without_a_size()
    {
        Assert.Throws<ArgumentException>(() => BrowserViewport.Validate(null, null, mobile: true, deviceScaleFactor: 1));
        Assert.Throws<ArgumentException>(() => BrowserViewport.Validate(null, null, mobile: false, deviceScaleFactor: 2));
    }
}

/// <summary>
/// The conversation's console buffer: what the browser logs has to reach the agent, log spam must not hide the
/// errors, and the same error must not be repeated in every tool result.
/// </summary>
public class BrowserConsoleTests
{
    [Fact]
    public void Keeps_entries_in_order_with_their_location()
    {
        var console = new BrowserConsole();
        console.Add("log", "hello");
        console.Add("error", "boom", "https://app.test/main.js:10:5");
        console.AddError("Uncaught TypeError: x is undefined\n  at main.js:4:1");

        long cursor = 0;
        var report = console.Describe(null, 50, ref cursor);

        Assert.Contains("3 message(s) retained (2 error(s), 0 warning(s))", report);
        Assert.Contains("log: hello", report);
        Assert.Contains("error: boom (https://app.test/main.js:10:5)", report);
        Assert.Contains("pageerror: Uncaught TypeError: x is undefined at main.js:4:1", report);
        Assert.True(report.IndexOf("log: hello", StringComparison.Ordinal) < report.IndexOf("error: boom", StringComparison.Ordinal));
        Assert.Equal(3, cursor);
    }

    [Fact]
    public void Filters_by_minimum_severity()
    {
        var console = new BrowserConsole();
        console.Add("debug", "trace-marker");
        console.Add("log", "log-marker");
        console.Add("warning", "warning-marker");
        console.Add("error", "error-marker");
        console.AddError("pageerror-marker");

        long cursor = 0;
        var errors = console.Describe("error", 50, ref cursor);
        Assert.Contains("error-marker", errors);
        Assert.Contains("pageerror-marker", errors);
        Assert.DoesNotContain("warning-marker", errors);
        Assert.DoesNotContain("log-marker", errors);

        var warnings = console.Describe("warning", 50, ref cursor);
        Assert.Contains("warning-marker", warnings);
        Assert.DoesNotContain("log-marker", warnings);

        var everything = console.Describe("all", 50, ref cursor);
        Assert.Contains("trace-marker", everything);
        Assert.Contains("log-marker", everything);
        Assert.Contains("warning-marker", everything);
        Assert.DoesNotContain("No message at or above", everything);

        Assert.DoesNotContain("warning-marker", console.Describe("error", 50, ref cursor));
    }

    [Fact]
    public void Rejects_an_unknown_level()
    {
        var error = Assert.Throws<ArgumentException>(() => BrowserConsole.Threshold("verbose"));
        Assert.Contains("error, warning, info or all", error.Message);
    }

    [Fact]
    public void Describe_returns_the_most_recent_entries_within_the_limit()
    {
        var console = new BrowserConsole();
        for (var i = 0; i < 10; i++) console.Add("log", $"line-{i}");

        long cursor = 0;
        var report = console.Describe(null, 3, ref cursor);
        Assert.Contains("line-7", report);
        Assert.Contains("line-9", report);
        Assert.DoesNotContain("line-6", report);
        Assert.Contains("7 older message(s) not shown", report);
    }

    [Fact]
    public void Log_spam_never_evicts_an_error()
    {
        var console = new BrowserConsole();
        console.Add("error", "the-only-error");
        for (var i = 0; i < BrowserConsole.Capacity + 50; i++) console.Add("log", $"line-{i}");

        Assert.Equal(BrowserConsole.Capacity, console.Count);
        long cursor = 0;
        var report = console.Describe("error", 10, ref cursor);
        Assert.Contains("the-only-error", report);
        var all = console.Describe(null, BrowserConsole.MaxLimit, ref cursor);
        Assert.Contains("line-349", all);
        Assert.DoesNotContain("line-49", all);
    }

    [Fact]
    public void A_full_buffer_of_errors_drops_the_oldest()
    {
        var console = new BrowserConsole();
        for (var i = 0; i < BrowserConsole.Capacity + 5; i++) console.AddError($"error-{i}");

        Assert.Equal(BrowserConsole.Capacity, console.Count);
        long cursor = 0;
        var report = console.Describe("error", BrowserConsole.MaxLimit, ref cursor);
        Assert.Contains("error-304", report);
        Assert.DoesNotContain("error-4 ", report);
        Assert.DoesNotContain("error-0 ", report);
    }

    [Fact]
    public void Summary_reports_new_errors_once_and_counts_warnings()
    {
        var console = new BrowserConsole();
        long cursor = 0;
        console.Add("error", "first-error");
        console.Add("warning", "careful");

        var first = console.TakeSummary(ref cursor);
        Assert.Contains("1 new error, 1 new warning", first);
        Assert.Contains("first-error", first);
        Assert.Equal("", console.TakeSummary(ref cursor));

        console.AddError("uncaught-error");
        var second = console.TakeSummary(ref cursor);
        Assert.Contains("1 new error", second);
        Assert.Contains("uncaught-error", second);
        Assert.DoesNotContain("first-error", second);
    }

    [Fact]
    public void Summary_caps_the_error_lines_and_points_to_the_console_action()
    {
        var console = new BrowserConsole();
        long cursor = 0;
        for (var i = 0; i < 8; i++) console.Add("error", $"error-{i}");

        var summary = console.TakeSummary(ref cursor);
        Assert.Contains("8 new errors", summary);
        Assert.Contains("3 more error(s)", summary);
        Assert.Contains("console action", summary);
        Assert.Contains("error-4", summary);
        Assert.DoesNotContain("error-7", summary);
    }

    [Fact]
    public void Reading_the_log_marks_it_as_reported()
    {
        var console = new BrowserConsole();
        console.Add("error", "boom");

        long cursor = 0;
        var report = console.Describe("all", 10, ref cursor);
        Assert.Contains("boom", report);
        Assert.Equal("", console.TakeSummary(ref cursor));
    }

    [Fact]
    public void Entries_are_single_lines_capped_in_length()
    {
        var console = new BrowserConsole();
        console.Add("log", "line one\nline two\tindented");

        long cursor = 0;
        var report = console.Describe(null, 10, ref cursor);
        Assert.Contains("line one line two indented", report);

        var huge = new string('x', BrowserConsole.MaxText + 100);
        console.Add("error", huge);
        report = console.Describe("error", 10, ref cursor);
        Assert.Contains(new string('x', BrowserConsole.MaxText) + "…", report);
    }

    [Fact]
    public void Messages_without_a_location_are_readable_and_empty_ones_are_labelled()
    {
        var console = new BrowserConsole();
        console.Add("clear", "");

        long cursor = 0;
        var report = console.Describe(null, 10, ref cursor);
        Assert.Contains("log: (empty message)", report);
        Assert.DoesNotContain("()", report);
    }
}

/// <summary>
/// Runs the real-browser tests serially with the rest of the suite: starting a browser is CPU-heavy for the first
/// seconds and the session-based tests around it poll with fixed budgets.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public class BrowserCollection
{
    public const string Name = "browser-e2e";
}

/// <summary>
/// End-to-end browser tests: they start a <em>real</em> installed browser, which is heavy enough to disturb the
/// timing-sensitive session tests that run beside them, so they only run with <c>SOFIA_TEST_BROWSER=1</c>
/// (<c>SOFIA_TEST_BROWSER=1 dotnet test --filter BrowserToolTests</c>). Without a browser installed they also
/// return early instead of failing.
/// </summary>
[Collection(BrowserCollection.Name)]
public class BrowserToolTests
{
    private static bool Enabled => Environment.GetEnvironmentVariable("SOFIA_TEST_BROWSER") is "1" or "true";

    private const string Home = """
        <html><head><title>Sofia test</title></head><body>
        <h1>Welcome</h1>
        <form onsubmit="document.getElementById('out').textContent = 'hello ' + document.getElementById('name').value; return false;">
          <input id="name" placeholder="Your name"><button type="submit">Go</button>
        </form>
        <div id="out">nothing yet</div>
        <a href="/next">Next page</a>
        </body></html>
        """;

    private const string Next = "<html><head><title>Second</title></head><body><h2>Second page</h2></body></html>";

    /// <summary>A page that fails in JavaScript: one console.log, one console.error and one uncaught exception.</summary>
    private const string ConsolePage = """
        <html><head><title>Console test</title></head><body>
        <h1>Console</h1>
        <script>console.log('log-marker'); console.error('console-error-marker');</script>
        <script>setTimeout(() => { throw new Error('uncaught-marker'); }, 0);</script>
        </body></html>
        """;

    private static ToolContext Context(string sessionId) => new()
    {
        Session = new Session { Id = sessionId },
        Workspace = new Workspace { Id = "ws_test" },
        Cwd = ".",
        Message = null!,
        Call = null!,
        Config = new ServerConfig(),
        Changes = null!,
        Host = null!,
    };

    private static async Task<ToolResult> RunAsync(BrowserTool tool, string sessionId, object args) =>
        await tool.ExecuteAsync(Context(sessionId), (JsonObject)JsonNode.Parse(JsonSerializer.Serialize(args))!, CancellationToken.None);

    private static async Task<string> OkAsync(BrowserTool tool, string sessionId, object args)
    {
        var result = await RunAsync(tool, sessionId, args);
        Assert.False(result.IsError, result.Output);
        return result.Output;
    }

    /// <summary>A machine without any browser cannot run this assertion; skip instead of failing the suite.</summary>
    private static bool NoBrowser(ToolResult result) =>
        result.IsError && (result.Output.Contains("No supported browser found", StringComparison.Ordinal)
            || result.Output.Contains("Could not start", StringComparison.Ordinal)
            || result.Output.Contains("did not expose its debug endpoint", StringComparison.Ordinal));

    private static Attachment SaveShot(byte[] bytes, string mime, string name, string directory)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, bytes);
        return new Attachment { Id = "att_shot", Name = name, Mime = mime, Kind = "image", Bytes = bytes.Length, Size = bytes.Length + " B", StoragePath = path };
    }

    [Fact]
    public async Task Opens_a_real_browser_headless_and_drives_it_through_refs()
    {
        if (!Enabled) return;
        // The suite runs without a display: the same installed browser, started with --headless=new.
        Environment.SetEnvironmentVariable("SOFIA_BROWSER_HEADLESS", "1");
        using var listener = new HttpListener();
        var port = Random.Shared.Next(20000, 40000);
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                var ctx = await listener.GetContextAsync();
                var bytes = Encoding.UTF8.GetBytes(ctx.Request.Url!.AbsolutePath == "/next" ? Next : Home);
                ctx.Response.ContentType = "text/html; charset=utf-8";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        });

        var dataDir = Directory.CreateTempSubdirectory("sofia-browser").FullName;
        var shotDir = Directory.CreateTempSubdirectory("sofia-shots").FullName;
        var options = new SofiaOptions { DataDir = dataDir };
        var url = $"http://127.0.0.1:{port}/";
        using (var db = new SofiaDb(options))
        {
            await using (var service = new BrowserService(db, options, new EventBus(), NullLogger<BrowserService>.Instance))
            {
                var tool = new BrowserTool(service, (bytes, mime, name) => SaveShot(bytes, mime, name, shotDir));

                var first = await RunAsync(tool, "ses_test", new { action = "navigate", url });
                if (NoBrowser(first)) return;
                Assert.False(first.IsError, first.Output);
                var snapshot = first.Output;
                Assert.Contains("Browser: ", snapshot);
                Assert.Contains("Title: Sofia test", snapshot);
                Assert.Contains("# Welcome", snapshot);
                Assert.Contains("textbox \"Your name\"", snapshot);
                Assert.Contains("button \"Go\"", snapshot);
                Assert.Contains("link \"Next page\"", snapshot);

                var live = service.Find("ses_test")!;
                Assert.False(string.IsNullOrWhiteSpace(live.EngineId));
                Assert.True(live.Headless);
                Assert.Contains($"0 * {url}", await OkAsync(tool, "ses_test", new { action = "tabs" }));

                var typed = await OkAsync(tool, "ses_test", new { action = "type", @ref = RefOf(snapshot, "textbox"), text = "Sofia", submit = true });
                Assert.Contains("hello Sofia", typed);

                var next = await OkAsync(tool, "ses_test", new { action = "click", @ref = RefOf(typed, "link \"Next page\"") });
                Assert.Contains("Title: Second", next);
                Assert.Contains("## Second page", next);

                var back = await OkAsync(tool, "ses_test", new { action = "back" });
                Assert.Contains("Title: Sofia test", back);

                var missing = await RunAsync(tool, "ses_test", new { action = "click", @ref = "e999" });
                Assert.True(missing.IsError);

                foreach (var args in new object[]
                         {
                             new { action = "screenshot" },
                             new { action = "screenshot", full_page = true },
                             new { action = "screenshot", @ref = RefOf(back, "link \"Next page\"") },
                         })
                {
                    var shot = await RunAsync(tool, "ses_test", args);
                    Assert.False(shot.IsError, shot.Output);
                    var image = Assert.Single(shot.Images!);
                    var jpeg = File.ReadAllBytes(image.StoragePath);
                    Assert.True(jpeg.Length > 500 && jpeg[0] == 0xFF && jpeg[1] == 0xD8, "expected a JPEG");
                }

                // The viewport action emulates a layout without touching the window, and reports what took effect.
                var emulated = await OkAsync(tool, "ses_test", new { action = "viewport", width = 400, height = 800 });
                Assert.Contains("400x800", emulated);
                Assert.Contains("Effective layout viewport: 400x800", emulated);
                Assert.Contains("OS window was not resized", emulated);
                var narrow = await OkAsync(tool, "ses_test", new { action = "evaluate", script = "() => matchMedia('(max-width: 500px)').matches" });
                Assert.Equal("true", narrow.Trim(), ignoreCase: true);
                var emulatedShot = await RunAsync(tool, "ses_test", new { action = "screenshot" });
                Assert.False(emulatedShot.IsError, emulatedShot.Output);
                var (emulatedWidth, emulatedHeight) = JpegSize(File.ReadAllBytes(Assert.Single(emulatedShot.Images!).StoragePath));
                Assert.Equal((400, 800), (emulatedWidth, emulatedHeight));

                // Session state, not per-tab: a new tab gets the same viewport back.
                await OkAsync(tool, "ses_test", new { action = "new_tab", url });
                var switched = await OkAsync(tool, "ses_test", new { action = "snapshot" });
                Assert.Contains("Viewport: 400x800", switched);
                Assert.Contains("Viewport 400x800", switched);
                await OkAsync(tool, "ses_test", new { action = "close_tab" });

                // Reset goes back to the window's own size and drops the note.
                var reset = await OkAsync(tool, "ses_test", new { action = "viewport" });
                Assert.Contains("cleared", reset);
                Assert.DoesNotContain("Effective layout viewport: 400x800", reset);
                Assert.DoesNotContain("Viewport: 400x800", await OkAsync(tool, "ses_test", new { action = "snapshot" }));
                var resetShot = await RunAsync(tool, "ses_test", new { action = "screenshot" });
                Assert.False(resetShot.IsError, resetShot.Output);
                var (resetWidth, _) = JpegSize(File.ReadAllBytes(Assert.Single(resetShot.Images!).StoragePath));
                Assert.True(resetWidth > 400, $"expected the window's own width after the reset, got {resetWidth}");

                // The window is remembered on disk so a restart can re-attach instead of opening a second one.
                var instance = Assert.Single(BrowserInstanceStore.Enumerate(service.BrowsersRoot)).Instance;
                Assert.Equal("ses_test", instance.SessionId);
                Assert.Equal(live.EngineId, instance.Engine);
                Assert.True(instance.Port > 0);
                Assert.True(instance.Pid > 0);

                // close stops the window and forgets it.
                Assert.Contains("closed", await OkAsync(tool, "ses_test", new { action = "close" }));
                Assert.Null(service.Find("ses_test"));
                Assert.Empty(BrowserInstanceStore.Enumerate(service.BrowsersRoot));
            }
        }
        listener.Stop();
        TryDelete(shotDir);
        TryDelete(dataDir);
    }

    [Fact]
    public async Task Asking_for_an_engine_that_is_not_installed_fails_with_a_list()
    {
        if (!Enabled) return;
        Environment.SetEnvironmentVariable("SOFIA_BROWSER_HEADLESS", "1");
        if (BrowserCatalog.Detect().Any(engine => engine.Id == "vivaldi")) return;
        var dataDir = Directory.CreateTempSubdirectory("sofia-browser").FullName;
        var options = new SofiaOptions { DataDir = dataDir };
        using (var db = new SofiaDb(options))
        {
            await using var service = new BrowserService(db, options, new EventBus(), NullLogger<BrowserService>.Instance);
            var tool = new BrowserTool(service, (bytes, mime, name) => SaveShot(bytes, mime, name, dataDir));
            var result = await RunAsync(tool, "ses_unknown_engine", new { action = "launch", browser = "vivaldi" });
            Assert.True(result.IsError);
            Assert.Contains("vivaldi", result.Output, StringComparison.OrdinalIgnoreCase);
        }
        TryDelete(dataDir);
    }

    /// <summary>
    /// A page that fails in JavaScript has to reach the agent: the acting result reports the errors logged since the
    /// previous call, the console action returns the retained log by severity, and nothing is repeated afterwards.
    /// </summary>
    [Fact]
    public async Task Reports_console_messages_and_uncaught_errors_to_the_agent()
    {
        if (!Enabled) return;
        Environment.SetEnvironmentVariable("SOFIA_BROWSER_HEADLESS", "1");
        using var listener = new HttpListener();
        var port = Random.Shared.Next(20000, 40000);
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                var ctx = await listener.GetContextAsync();
                var bytes = Encoding.UTF8.GetBytes(ConsolePage);
                ctx.Response.ContentType = "text/html; charset=utf-8";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        });

        var dataDir = Directory.CreateTempSubdirectory("sofia-browser").FullName;
        var options = new SofiaOptions { DataDir = dataDir };
        var url = $"http://127.0.0.1:{port}/";
        using (var db = new SofiaDb(options))
        {
            await using var service = new BrowserService(db, options, new EventBus(), NullLogger<BrowserService>.Instance);
            var tool = new BrowserTool(service, (bytes, mime, name) => SaveShot(bytes, mime, name, dataDir));

            var opened = await RunAsync(tool, "ses_console", new { action = "navigate", url });
            if (NoBrowser(opened))
            {
                listener.Stop();
                TryDelete(dataDir);
                return;
            }
            Assert.False(opened.IsError, opened.Output);

            // The page logs while it parses; read it again until the errors show up in the automatic summary.
            var output = opened.Output;
            for (var attempt = 0; attempt < 50 && !output.Contains("console-error-marker", StringComparison.Ordinal); attempt++)
            {
                await Task.Delay(100);
                output = await OkAsync(tool, "ses_console", new { action = "evaluate", script = "() => 1" });
            }
            Assert.Contains("console-error-marker", output);
            Assert.Contains("new error", output);

            // Both kinds of failure are retained, and the level filter separates console.log from the errors.
            var errors = await OkAsync(tool, "ses_console", new { action = "console", level = "error" });
            Assert.Contains("console-error-marker", errors);
            Assert.Contains("pageerror:", errors);
            Assert.Contains("uncaught-marker", errors);
            Assert.DoesNotContain("log-marker", errors);

            var all = await OkAsync(tool, "ses_console", new { action = "console" });
            Assert.Contains("log-marker", all);

            // A message is reported once: the following results do not repeat it.
            var after = await OkAsync(tool, "ses_console", new { action = "snapshot" });
            Assert.DoesNotContain("new error", after);
            Assert.DoesNotContain("console-error-marker", after);
            Assert.Contains("# Console", after);

            await OkAsync(tool, "ses_console", new { action = "close" });
        }
        listener.Stop();
        TryDelete(dataDir);
    }

    /// <summary>
    /// Closing the last tab is how the user closes the window, so Chromium must be allowed to exit there. The old
    /// fallback opened a replacement page immediately, and a target created while the window was going away kept the
    /// browser alive: the window "closed and came back" with a fresh about:blank tab (reported 2026-11-19).
    /// </summary>
    [Fact]
    public async Task Closing_the_last_tab_closes_the_window_instead_of_reopening_it()
    {
        if (!Enabled) return;
        Environment.SetEnvironmentVariable("SOFIA_BROWSER_HEADLESS", "1");
        var dataDir = Directory.CreateTempSubdirectory("sofia-browser").FullName;
        var options = new SofiaOptions { DataDir = dataDir };
        using (var db = new SofiaDb(options))
        {
            await using var service = new BrowserService(db, options, new EventBus(), NullLogger<BrowserService>.Instance);
            var tool = new BrowserTool(service, (bytes, mime, name) => SaveShot(bytes, mime, name, dataDir));

            var opened = await RunAsync(tool, "ses_last_tab", new { action = "navigate", url = "about:blank" });
            if (NoBrowser(opened)) return;
            Assert.False(opened.IsError, opened.Output);
            Assert.NotNull(service.Find("ses_last_tab"));

            var closed = await RunAsync(tool, "ses_last_tab", new { action = "close_tab" });
            Assert.False(closed.IsError, closed.Output);
            Assert.Contains("last tab", closed.Output, StringComparison.OrdinalIgnoreCase);

            // The browser must exit on its own and the service forget the session; a replacement page would keep it.
            for (var attempt = 0; attempt < 100 && service.Find("ses_last_tab") is not null; attempt++) await Task.Delay(100);
            Assert.Null(service.Find("ses_last_tab"));

            // Asking again opens a new window, so a closed window is never a dead end for the agent.
            var reopened = await RunAsync(tool, "ses_last_tab", new { action = "snapshot" });
            Assert.False(reopened.IsError, reopened.Output);
            Assert.NotNull(service.Find("ses_last_tab"));
            await OkAsync(tool, "ses_last_tab", new { action = "close" });
        }
        TryDelete(dataDir);
    }

    /// <summary>
    /// Uploading is the one browser action that moves local files into a web page, so all three shapes pages use
    /// must work: a real file input, a button that opens the native picker, and a drop zone without any input.
    /// </summary>
    [Fact]
    public async Task Uploads_files_into_an_input_a_chooser_button_and_a_drop_zone()
    {
        if (!Enabled) return;
        Environment.SetEnvironmentVariable("SOFIA_BROWSER_HEADLESS", "1");
        using var listener = new HttpListener();
        var port = Random.Shared.Next(20000, 40000);
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                var ctx = await listener.GetContextAsync();
                var bytes = Encoding.UTF8.GetBytes(UploadPage);
                ctx.Response.ContentType = "text/html; charset=utf-8";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        });

        var dataDir = Directory.CreateTempSubdirectory("sofia-upload-e2e").FullName;
        var options = new SofiaOptions { DataDir = dataDir };
        var first = Path.Combine(dataDir, "report.txt");
        var second = Path.Combine(dataDir, "logo.png");
        await File.WriteAllTextAsync(first, "hello upload");
        await File.WriteAllBytesAsync(second, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02]);

        using (var db = new SofiaDb(options))
        {
            await using (var service = new BrowserService(db, options, new EventBus(), NullLogger<BrowserService>.Instance))
            {
                var tool = new BrowserTool(service, (bytes, mime, name) => SaveShot(bytes, mime, name, dataDir));
                var opened = await RunAsync(tool, "ses_upload", new { action = "navigate", url = $"http://127.0.0.1:{port}/" });
                if (NoBrowser(opened)) return;
                Assert.False(opened.IsError, opened.Output);

                // A file field shows what it accepts, so the agent picks the right file before uploading.
                Assert.Contains("accept=\"image/*\"", opened.Output);
                Assert.Contains("[multiple]", opened.Output);

                var intoInput = await OkAsync(tool, "ses_upload", new { action = "upload", @ref = RefOf(opened.Output, "file-input"), files = new[] { first } });
                Assert.Contains("Attached report.txt", intoInput);
                Assert.Contains("avatar:report.txt|12", intoInput);
                Assert.Contains("[1 file(s): report.txt]", intoInput);

                var throughChooser = await OkAsync(tool, "ses_upload", new { action = "upload", @ref = RefOf(opened.Output, "button \"Choose from computer\""), files = new[] { first } });
                Assert.Contains("through the file chooser", throughChooser);
                Assert.Contains("chooser:report.txt|12", throughChooser);

                // A drop zone has no input at all: Chromium receives the file paths as a real browser drag.
                var dropped = await OkAsync(tool, "ses_upload", new { action = "upload", @ref = RefOf(opened.Output, "button \"Drop files here\""), files = new[] { first, second } });
                Assert.Contains("Dropped report.txt (12 B), logo.png (10 B)", dropped);
                Assert.Contains("with a native drag", dropped);
                Assert.Contains("drop:report.txt|12,logo.png|10", dropped);

                // A large file never travels through the debugging connection: a 30 MB drop used to break it.
                var big = Path.Combine(dataDir, "master.bin");
                using (var stream = File.Create(big)) stream.SetLength(30L * 1024 * 1024);
                var bigDrop = await OkAsync(tool, "ses_upload", new { action = "upload", @ref = RefOf(opened.Output, "button \"Drop files here\""), files = new[] { big } });
                Assert.Contains("Dropped master.bin", bigDrop);
                Assert.Contains("with a native drag", bigDrop);
                Assert.Contains("drop:master.bin|31457280", bigDrop);

                // The connection must still work after that drop (the reported failure mode).
                var alive = await OkAsync(tool, "ses_upload", new { action = "snapshot" });
                Assert.Contains("# Upload", alive);
                Assert.NotNull(service.Find("ses_upload"));

                // …and a large file is accepted by the input path too (it used to be refused at 25 MB).
                var bigInput = await OkAsync(tool, "ses_upload", new { action = "upload", @ref = RefOf(opened.Output, "file-input"), files = new[] { big } });
                Assert.Contains("Attached master.bin", bigInput);
                Assert.Contains("avatar:master.bin|31457280", bigInput);

                await OkAsync(tool, "ses_upload", new { action = "close" });
            }
        }
        listener.Stop();
        TryDelete(dataDir);
    }

    /// <summary>
    /// The user reported the agent losing its window and a second one opening when it tried to assume control again.
    /// Two things must hold: a lost <c>instance.json</c> is recovered from Chromium's own debug port, and a window
    /// another conversation owns can be claimed (the <c>attach</c> action) instead of opening a new one.
    /// </summary>
    [Fact]
    public async Task Re_attaches_a_window_whose_record_was_lost_and_comes_back_to_a_live_window()
    {
        if (!Enabled) return;
        Environment.SetEnvironmentVariable("SOFIA_BROWSER_HEADLESS", "1");
        var dataDir = Directory.CreateTempSubdirectory("sofia-reattach").FullName;
        var options = new SofiaOptions { DataDir = dataDir };
        using (var db = new SofiaDb(options))
        {
            await using var service = new BrowserService(db, options, new EventBus(), NullLogger<BrowserService>.Instance);
            // A second server process on the same data dir (the restart case). It is disposed last, because a
            // headless window cannot be closed by anyone but its owner.
            await using var restarted = new BrowserService(db, options, new EventBus(), NullLogger<BrowserService>.Instance);
            var tool = new BrowserTool(service, (bytes, mime, name) => SaveShot(bytes, mime, name, dataDir));
            // Both conversations exist: a live owner is what makes the claim rules apply (a deleted one is an orphan).
            db.Sessions.Upsert(new Session { Id = "ses_owner", WorkspaceId = "ws_test", Title = "owner" });
            db.Sessions.Upsert(new Session { Id = "ses_claimer", WorkspaceId = "ws_test", Title = "claimer" });

            var opened = await RunAsync(tool, "ses_owner", new { action = "navigate", url = "about:blank" });
            if (NoBrowser(opened)) return;
            Assert.False(opened.IsError, opened.Output);

            var owner = service.Find("ses_owner")!;
            var profileDir = owner.ProfileDir;
            var instance = Assert.Single(BrowserInstanceStore.Enumerate(service.BrowsersRoot)).Instance;
            Assert.True(instance.Port > 0);
            Assert.True(instance.Pid > 0);
            // Chromium itself recorded the port in the profile, whatever happens to the record file.
            Assert.Equal(instance.Port, BrowserInstanceStore.ReadDebugPort(profileDir));

            // The record is gone (a crash between start and write, or a deleted file): the window must still be found.
            BrowserInstanceStore.Delete(profileDir);
            var recovered = await restarted.EnsureAsync("ses_owner", null, null, CancellationToken.None);
            Assert.Equal(instance.Port, BrowserInstanceStore.ReadDebugPort(profileDir));
            Assert.NotEqual(owner, recovered);
            Assert.Equal("ses_owner", recovered.Id);
            var snapshot = await OkAsync(new BrowserTool(restarted, (bytes, mime, name) => SaveShot(bytes, mime, name, dataDir)),
                "ses_owner", new { action = "snapshot" });
            Assert.Contains("Browser: ", snapshot);

            // Two servers on the same data dir see the same window: the claim is refused while it is in use.
            var windows = await OkAsync(tool, "ses_claimer", new { action = "windows" });
            Assert.Contains("ses_owner", windows);
            using (await owner.BeginAgentAsync(CancellationToken.None))
            {
                var refused = await RunAsync(tool, "ses_claimer", new { action = "attach", target = "session:ses_owner" });
                Assert.True(refused.IsError);
                Assert.Contains("driving that window right now", refused.Output);
            }

            // An orphan window (its conversation is gone) may be adopted: no second window, same port.
            Assert.NotNull(service.Find("ses_owner"));
            db.Sessions.Delete("ses_owner");
            var claimed = await OkAsync(tool, "ses_claimer", new { action = "attach", target = "session:ses_owner" });
            Assert.Contains("Took over", claimed);
            Assert.Null(service.Find("ses_owner"));
            var mine = service.Find("ses_claimer");
            Assert.NotNull(mine);
            Assert.Equal(owner.ProfileDir, mine!.ProfileDir);

            // Asking again is a no-op, not a second window.
            var again = await OkAsync(tool, "ses_claimer", new { action = "attach" });
            Assert.Contains("already under control", again);

            await OkAsync(tool, "ses_claimer", new { action = "close" });
        }
        TryDelete(dataDir);
    }

    private const string UploadPage = """
        <html><head><title>Upload test</title></head><body>
        <h1>Upload</h1>
        <label>Avatar <input id="avatar" type="file" name="avatar" accept="image/*" multiple></label>
        <button type="button" onclick="document.getElementById('chooser').click()">Choose from computer</button>
        <input id="chooser" type="file" style="display:none">
        <div id="drop" role="button" tabindex="0">Drop files here</div>
        <pre id="out">nothing</pre>
        <script>
          const log = [];
          const show = (who, files) => {
            log.push(who + ':' + [...files].map(f => f.name + '|' + f.size).join(','));
            document.getElementById('out').textContent = log.join('\n');
          };
          document.getElementById('avatar').addEventListener('change', e => show('avatar', e.target.files));
          document.getElementById('chooser').addEventListener('change', e => show('chooser', e.target.files));
          const zone = document.getElementById('drop');
          zone.addEventListener('dragover', e => e.preventDefault());
          zone.addEventListener('drop', e => { e.preventDefault(); show('drop', e.dataTransfer.files); });
        </script>
        </body></html>
        """;

    /// <summary>
    /// Clicking is the action agents report as "timing out" on real apps: a pointer-intercepting overlay or a disabled
    /// control made Sofia wait the full 15 s and answer "may be hidden or covered". A covered element is now clicked
    /// on the element itself (the fallback agents improvised), naming the blocker, and a disabled one fails at once
    /// with the real reason instead of being forced.
    /// </summary>
    [Fact]
    public async Task Clicks_through_an_overlay_and_refuses_to_force_a_disabled_element()
    {
        if (!Enabled) return;
        Environment.SetEnvironmentVariable("SOFIA_BROWSER_HEADLESS", "1");
        using var listener = new HttpListener();
        var port = Random.Shared.Next(20000, 40000);
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                var ctx = await listener.GetContextAsync();
                var bytes = Encoding.UTF8.GetBytes(ClickPage);
                ctx.Response.ContentType = "text/html; charset=utf-8";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        });

        var dataDir = Directory.CreateTempSubdirectory("sofia-click").FullName;
        var options = new SofiaOptions { DataDir = dataDir };
        using (var db = new SofiaDb(options))
        {
            await using (var service = new BrowserService(db, options, new EventBus(), NullLogger<BrowserService>.Instance))
            {
                var tool = new BrowserTool(service, (bytes, mime, name) => SaveShot(bytes, mime, name, dataDir));
                var opened = await RunAsync(tool, "ses_click", new { action = "navigate", url = $"http://127.0.0.1:{port}/" });
                if (NoBrowser(opened)) return;
                Assert.False(opened.IsError, opened.Output);

                // A mask covers every point of this button: no pointer can reach it, so the click is dispatched on
                // the element and the result names what was in the way.
                var coveredAt = System.Diagnostics.Stopwatch.StartNew();
                var covered = await OkAsync(tool, "ses_click", new { action = "click", @ref = RefOf(opened.Output, "button \"Save draft\"") });
                coveredAt.Stop();
                Assert.Contains("with a DOM click", covered);
                Assert.Contains("div#mask", covered);
                Assert.Contains("blocked", covered);           // the page's own handler ran
                Assert.True(coveredAt.Elapsed < TimeSpan.FromSeconds(10), $"the covered click waited {coveredAt.Elapsed}");

                // The page's own "no": reported immediately, never forced.
                var disabledAt = System.Diagnostics.Stopwatch.StartNew();
                var disabled = await RunAsync(tool, "ses_click", new { action = "click", @ref = RefOf(opened.Output, "button \"Disabled action\"") });
                disabledAt.Stop();
                Assert.True(disabled.IsError, disabled.Output);
                Assert.Contains("is disabled", disabled.Output);
                Assert.True(disabledAt.Elapsed < TimeSpan.FromSeconds(5), $"the disabled click waited {disabledAt.Elapsed}");
                Assert.DoesNotContain("DOM click", disabled.Output);
                Assert.DoesNotContain("forced pointer", disabled.Output);

                // A plain button still takes the ordinary path, and force is available when the agent asks for it.
                var plain = await OkAsync(tool, "ses_click", new { action = "click", @ref = RefOf(opened.Output, "button \"Free action\"") });
                Assert.Contains("Clicked e", plain);
                Assert.Contains("free", plain);
                Assert.DoesNotContain("DOM click", plain);
                var forced = await OkAsync(tool, "ses_click", new { action = "click", @ref = RefOf(opened.Output, "button \"Free action\""), force = true });
                Assert.Contains("forced pointer click", forced);

                await OkAsync(tool, "ses_click", new { action = "close" });
            }
        }
        listener.Stop();
        TryDelete(dataDir);
    }

    /// <summary>
    /// A windowed Chrome that the user's other windows cover must stay visible to the page: Chrome's native window
    /// occlusion otherwise marks it hidden (no animation frames, 1 Hz timers), which stalls Playwright's actionability
    /// checks and the page's own transition/close events (reported 2026-12-20).
    /// </summary>
    [Fact]
    public async Task A_windowed_browser_stays_visible_and_renders_animation_frames()
    {
        if (!Enabled || !HasDesktop()) return;
        var previous = Environment.GetEnvironmentVariable("SOFIA_BROWSER_HEADLESS");
        Environment.SetEnvironmentVariable("SOFIA_BROWSER_HEADLESS", "0");
        var dataDir = Directory.CreateTempSubdirectory("sofia-visible").FullName;
        var options = new SofiaOptions { DataDir = dataDir };
        try
        {
            using var db = new SofiaDb(options);
            await using var service = new BrowserService(db, options, new EventBus(), NullLogger<BrowserService>.Instance);
            var tool = new BrowserTool(service, (bytes, mime, name) => SaveShot(bytes, mime, name, dataDir));

            var opened = await RunAsync(tool, "ses_visible", new { action = "navigate", url = "about:blank" });
            if (NoBrowser(opened)) return;
            Assert.False(opened.IsError, opened.Output);
            Assert.False(service.Find("ses_visible")!.Headless);

            var state = await OkAsync(tool, "ses_visible", new { action = "evaluate", script = "() => document.visibilityState" });
            Assert.Equal("visible", state.Trim());

            // A hidden page gets no frames; the timeout keeps the assertion from hanging when that regresses.
            var frames = await OkAsync(tool, "ses_visible", new
            {
                action = "evaluate",
                script = "(async()=>{let n=0;const t0=performance.now();await new Promise(r=>{const stop=setTimeout(r,700);" +
                         "const tick=()=>{n++;if(performance.now()-t0<500)requestAnimationFrame(tick);else{clearTimeout(stop);r()}};" +
                         "requestAnimationFrame(tick)});return n})()",
            });
            Assert.True(int.TryParse(frames.Trim(), out var count) && count > 10, $"expected animation frames, got '{frames}'");

            var focused = await OkAsync(tool, "ses_visible", new { action = "focus" });
            Assert.Contains("Page visibility: visible", focused);
            await OkAsync(tool, "ses_visible", new { action = "close" });
        }
        finally
        {
            Environment.SetEnvironmentVariable("SOFIA_BROWSER_HEADLESS", previous);
            TryDelete(dataDir);
        }
    }

    /// <summary>
    /// A minimized window makes the page hidden; clicking must restore the window instead of waiting out Playwright's
    /// 15 s stability timeout.
    /// </summary>
    [Fact]
    public async Task A_click_on_a_minimized_window_restores_it_instead_of_timing_out()
    {
        if (!Enabled || !OperatingSystem.IsWindows() || !HasDesktop()) return;
        var previous = Environment.GetEnvironmentVariable("SOFIA_BROWSER_HEADLESS");
        Environment.SetEnvironmentVariable("SOFIA_BROWSER_HEADLESS", "0");
        var dataDir = Directory.CreateTempSubdirectory("sofia-min").FullName;
        var options = new SofiaOptions { DataDir = dataDir };
        try
        {
            using var db = new SofiaDb(options);
            await using var service = new BrowserService(db, options, new EventBus(), NullLogger<BrowserService>.Instance);
            var tool = new BrowserTool(service, (bytes, mime, name) => SaveShot(bytes, mime, name, dataDir));

            var opened = await RunAsync(tool, "ses_min", new { action = "navigate", url = "about:blank" });
            if (NoBrowser(opened)) return;
            Assert.False(opened.IsError, opened.Output);
            await OkAsync(tool, "ses_min", new { action = "evaluate", script = "() => { document.body.innerHTML = '<button id=\"go\" onclick=\"window.hit=1\">Free action</button>'; return true; }" });
            var snapshot = await OkAsync(tool, "ses_min", new { action = "snapshot" });
            var live = service.Find("ses_min")!;
            var instance = BrowserInstanceStore.Read(live.ProfileDir);
            Assert.NotNull(instance);
            var window = WindowCapture.Create().List().FirstOrDefault(w => w.Pid == instance!.Pid);
            if (window is null) return;   // No visible native window to minimize (unexpected on a desktop).

            var hwnd = new IntPtr(long.Parse(window.Id, System.Globalization.CultureInfo.InvariantCulture));
            ShowWindow(hwnd, 6);   // SW_MINIMIZE
            var visibility = "";
            for (var attempt = 0; attempt < 40; attempt++)
            {
                visibility = (await OkAsync(tool, "ses_min", new { action = "evaluate", script = "() => document.visibilityState" })).Trim();
                if (visibility == "hidden") break;
                await Task.Delay(100);
            }
            if (visibility != "hidden")
            {
                await OkAsync(tool, "ses_min", new { action = "close" });
                return;   // The window manager did not minimize it in this session; nothing to assert.
            }

            var clickAt = System.Diagnostics.Stopwatch.StartNew();
            var clicked = await OkAsync(tool, "ses_min", new { action = "click", @ref = RefOf(snapshot, "button \"Free action\"") });
            clickAt.Stop();
            Assert.Contains("Clicked", clicked);
            Assert.True(clickAt.Elapsed < TimeSpan.FromSeconds(10), $"the click on the minimized window took {clickAt.Elapsed}");
            var hit = await OkAsync(tool, "ses_min", new { action = "evaluate", script = "() => String(window.hit || '')" });
            Assert.Equal("1", hit.Trim());
            await OkAsync(tool, "ses_min", new { action = "close" });
        }
        finally
        {
            Environment.SetEnvironmentVariable("SOFIA_BROWSER_HEADLESS", previous);
            TryDelete(dataDir);
        }
    }

    private static bool HasDesktop() =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
        || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const string ClickPage = """
        <html><head><title>Click test</title></head><body>
        <h1>Click</h1>
        <div style="position:relative;display:inline-block">
          <button id="blocked" onclick="hit('blocked')">Save draft</button>
          <div id="mask" style="position:absolute;inset:-4px;background:rgba(0,0,0,.15)"></div>
        </div>
        <button id="disabled" disabled onclick="hit('disabled')">Disabled action</button>
        <button id="free" onclick="hit('free')">Free action</button>
        <pre id="out">nothing</pre>
        <script>
          const log = [];
          window.hit = (what) => { log.push(what); document.getElementById('out').textContent = log.join(','); };
        </script>
        </body></html>
        """;

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A headless browser may still be releasing its profile; the OS cleans temp up later.
        }
    }

    private static string RefOf(string snapshot, string marker)
    {
        var line = snapshot.Split('\n').First(l => l.Contains(marker));
        return line[(line.IndexOf('[') + 1)..line.IndexOf(']')];
    }

    /// <summary>Reads the pixel size from a JPEG's SOF marker, so screenshots are asserted, not trusted.</summary>
    private static (int Width, int Height) JpegSize(byte[] jpeg)
    {
        var i = 2;
        while (i < jpeg.Length - 9)
        {
            if (jpeg[i] != 0xFF) { i++; continue; }
            var marker = jpeg[i + 1];
            var length = (jpeg[i + 2] << 8) | jpeg[i + 3];
            if (marker is 0xC0 or 0xC1 or 0xC2)
                return (((jpeg[i + 7] << 8) | jpeg[i + 8]), ((jpeg[i + 5] << 8) | jpeg[i + 6]));
            i += 2 + length;
        }
        return (0, 0);
    }
}
