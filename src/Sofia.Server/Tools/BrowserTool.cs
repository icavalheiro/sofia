using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Sofia.Server.Browser;
using Sofia.Server.Domain;
using Sofia.Server.Infrastructure;

namespace Sofia.Server.Tools;

/// <summary>
/// Drives the conversation's real browser window — an installed Chrome-family browser or Firefox, opened on the
/// desktop of the machine running Sofia. The page is read as a text snapshot whose interactive elements carry short
/// refs (e1, e2…); the user works in the same window natively, so refs may go stale between calls.
/// </summary>
public sealed partial class BrowserTool(BrowserService browser, Func<byte[], string, string, Attachment>? saveImage = null) : ITool
{
    private const int MaxShotHeight = 6000;

    private static readonly string[] Actions =
    [
        "launch", "navigate", "snapshot", "screenshot", "viewport", "click", "hover", "type", "select", "press", "scroll",
        "wait", "back", "forward", "reload", "evaluate", "console", "tabs", "new_tab", "switch_tab", "close_tab", "close",
        "focus", "attach", "windows", "upload",
    ];

    public string Name => "browser";

    public string Description =>
        "Drive a real web browser window on the desktop of the machine running Sofia (an installed Chrome-family browser by " +
        "default, Firefox optionally). Open pages, read them as a text snapshot where interactive elements have refs (e1, e2…), " +
        "then click, type, select, press keys and scroll. Typical loop: launch or navigate, read the snapshot, act on a ref, read " +
        "the new snapshot. Refs are renumbered by every snapshot, so use refs from the latest one. " +
        "A click that would be blocked by an overlay (a toast, a backdrop, a sticky bar) is forced past it automatically and the " +
        "result names what covered the element — check the snapshot before assuming the click reached the page; pass force: true " +
        "to skip Playwright's actionability checks yourself. " +
        "The window is the user's: they can click, type, scroll, right-click, open DevTools, upload files and log in while you " +
        "work, so never assume the page is where your last call left it — take a new snapshot before acting. " +
        "'browser' picks the engine (auto = first installed Chrome-family browser; chrome, edge, brave, vivaldi, opera, chromium " +
        "and firefox are accepted; Firefox is experimental). 'screenshot' is the only way you see the page: use it for layout, " +
        "charts and images when you can see images, otherwise rely on snapshot. 'viewport' emulates a layout viewport without " +
        "touching the user's window (width/height plus optional mobile/device_scale_factor; call it again without a size to reset), " +
        "so media queries, flex wrapping and screenshots follow the emulated size — use it for responsive/mobile layout checks, " +
        "because window.resizeTo is a silent no-op in a window the page did not open. " +
        "When the conversation lost its window (a restart, a window opened by another conversation, or a window the user still " +
        "has open), 'windows' lists the browser windows of this Sofia data dir with their conversation, port and idle state, and " +
        "'attach' takes one over — target 'session:<id>' for a specific conversation, 'port:<n>' for a specific window, nothing " +
        "for the most recent claimable one. A window another conversation is driving right now is refused: never open a second " +
        "window to work around that. " +
        "'upload' attaches local files to a file field: give 'ref' of the <input type=file> (or of the button that opens the " +
        "file picker, or of the drop zone) and 'files' (absolute paths, at most 10 files per call). There is no size limit — the " +
        "files are handed to the browser by path, and a drop on a Chrome-family browser is a real browser drag — so a large " +
        "master file is fine. Files outside the workspace need the user's approval. " +
        "'close' closes the window; until then it stays " +
        "open for the user. Prefer web_fetch/web_search for plain reading. " +
        "Console output is recorded for the conversation (console messages, uncaught exceptions and crashes): every call reports the " +
        "errors logged since the previous one, and 'console' returns the stored log filtered by level (error, warning, info or all) " +
        "and capped by limit — use it to diagnose a page that fails in JavaScript.";

    public ToolKind Kind => ToolKind.Browser;

    public JsonObject Parameters => Schema.Object(
        ("action", Schema.Enum("What to do. launch (browser?) · navigate (url, browser?) · snapshot · screenshot (ref?, full_page?) · viewport (width?, height?, mobile?, device_scale_factor?) · " +
            "click (ref, force?) · hover (ref) · type (ref?, text, submit?) · select (ref, value) · press (key, ref?) · scroll (direction up|down|top|bottom, amount?, ref?) · " +
            "wait (seconds? or text?) · back · forward · reload · evaluate (script) · console (level?, limit?) · tabs · new_tab (url?) · switch_tab (tab) · close_tab (tab?) · " +
            "focus · attach (target?) · windows · upload (ref?, files) · close.", Actions), true),
        ("url", Schema.String("Address for navigate/new_tab. Bare hosts get https://; plain text becomes a web search."), false),
        ("browser", Schema.Enum("Browser to use for launch/navigate. 'auto' (default) picks the first installed Chrome-family browser; Firefox is experimental.",
            BrowserCatalog.Auto, "chrome", "edge", "brave", "vivaldi", "opera", "chromium", "firefox"), false),
        ("ref", Schema.String("Element ref from the latest snapshot, e.g. e12."), false),
        ("text", Schema.String("Text to type (type) or to wait for (wait)."), false),
        ("value", Schema.String("Option value or label to choose (select)."), false),
        ("key", Schema.String("Key or combo for press, e.g. Enter, Escape, Tab, ArrowDown, Control+a."), false),
        ("submit", Schema.Boolean("Press Enter after typing (type)."), false),
        ("full_page", Schema.Boolean("Capture the whole scrollable page instead of the visible viewport (screenshot; capped at 6000px tall)."), false),
        ("width", Schema.Integer("Emulated layout width for the viewport action, 200-4096 px (screenshots and media queries follow it). Needs height."), false),
        ("height", Schema.Integer("Emulated layout height for the viewport action, 200-4096 px. Needs width; omit both to reset to the window size."), false),
        ("mobile", Schema.Boolean("Emulate device-style viewport/meta handling (viewport action; no user-agent or touch change)."), false),
        ("device_scale_factor", Schema.Number("Device pixel ratio to emulate, 0.1-4 (viewport action; default 1). dsf 2 makes a 400x800 layout capture at 800x1600 px."), false),
        ("direction", Schema.Enum("Scroll direction.", "up", "down", "top", "bottom"), false),
        ("amount", Schema.Integer("Pixels to scroll (default: most of a screen)."), false),
        ("seconds", Schema.Integer("Seconds to wait (max 30)."), false),
        ("script", Schema.String("JavaScript expression or function to evaluate in the page; the result is returned as JSON."), false),
        ("level", Schema.Enum("Console entries to return, by minimum severity: error (errors and uncaught exceptions), warning (plus warnings), info (plus console.log/info) or all (also debug and trace; the default).",
            "error", "warning", "info", "all"), false),
        ("limit", Schema.Integer("How many console entries to return, most recent last (default 50, max 200)."), false),
        ("tab", Schema.Integer("Tab number from the tabs action (0-based)."), false),
        ("target", Schema.String("Which window the attach action takes over: nothing (the most recent claimable one), 'session:<id>' or 'port:<n>'."), false),
        ("files", Schema.Array("Absolute paths of the files to attach (upload). At most 10 files per call, no size limit (the browser gets the paths, and a drop on Chromium is a native drag). Paths outside the workspace need the user's approval.",
            Schema.String("Absolute file path.")), false),
        ("force", Schema.Boolean("click only: skip Playwright's actionability checks (visibility, stability, pointer interception). Use it when the element is deliberately behind an overlay; the result then tells you to verify the effect."), false),
        ("saveTo", Schema.String("Optional absolute file path to also save the screenshot to (for post-processing)."), false));

    public string Summarize(JsonObject args)
    {
        var action = Args.Optional(args, "action") ?? "";
        var detail = Args.Optional(args, "url") ?? Args.Optional(args, "ref") ?? Args.Optional(args, "key") ?? Args.Optional(args, "text") ??
                     Args.Optional(args, "level") ?? Args.Optional(args, "target") ?? "";
        if (action == "upload" && BrowserUploads.Paths(args) is { Count: > 0 } files)
            detail = files.Count == 1 ? Path.GetFileName(files[0]) : $"{files.Count} files ({Path.GetFileName(files[0])}…)";
        return Text.FirstLine($"{action} {detail}".Trim(), 120);
    }

    public async Task<ToolResult> ExecuteAsync(ToolContext ctx, JsonObject args, CancellationToken ct)
    {
        var action = Args.Required(args, "action").Trim().ToLowerInvariant();
        if (!Actions.Contains(action)) return ToolResult.Fail($"Unknown action '{action}'. Actions: {string.Join(", ", Actions)}.");
        var rootId = ctx.Session.ParentId ?? ctx.Session.Id;
        if (action == "close")
        {
            await browser.CloseAsync(rootId);
            return ToolResult.Ok("Browser window closed.");
        }
        if (action == "windows")
        {
            var windows = browser.Windows();
            var text = $"{BrowserWindows.Describe(windows, rootId, DateTimeOffset.UtcNow)}\n" +
                       "Use attach (optionally with target 'session:<id>' or 'port:<n>') to take one over; a window another " +
                       "conversation is driving right now cannot be claimed.";
            return ToolResult.Ok(Text.Truncate(text, ctx.Config.MaxToolOutput));
        }
        if (action == "attach")
        {
            BrowserSession? attached = null;
            try
            {
                var (claimed, report) = await browser.AttachAsync(rootId, ctx.Workspace.Id, Args.Optional(args, "target"), ct);
                attached = claimed;
                if (claimed.Pages.Count == 0) await claimed.OpenTabAsync();
                await claimed.BringToFrontAsync();
                using var claimScope = await claimed.BeginAgentAsync(ct);
                return ToolResult.Ok(await DescribeAsync(claimed, $"{Prefix(claimed)}{report} {PageVisibility(await claimed.VisibilityStateAsync())}", ctx.Config.MaxToolOutput));
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                return ToolResult.Fail(ex.Message);
            }
            catch (PlaywrightException ex)
            {
                return ToolResult.Fail($"{EnginePrefix(attached)}Could not read the claimed window: {Text.FirstLine(ex.Message, 300)}");
            }
            catch (TimeoutException ex)
            {
                return ToolResult.Fail($"{EnginePrefix(attached)}Could not read the claimed window: {Text.FirstLine(ex.Message, 300)}");
            }
        }

        BrowserSession session;
        try
        {
            session = await browser.EnsureAsync(rootId, ctx.Workspace.Id, Args.Optional(args, "browser"), ct);
        }
        catch (InvalidOperationException ex)
        {
            return ToolResult.Fail(ex.Message);
        }

        // A window the user closed leaves this session behind while Chromium finishes exiting (and a browser kept
        // alive in the background has no pages at all). The agent asked for the browser, so give it a fresh window
        // instead of a session without a page.
        if (session.Pages.Count == 0)
        {
            await browser.CloseAsync(rootId);
            try
            {
                session = await browser.EnsureAsync(rootId, ctx.Workspace.Id, Args.Optional(args, "browser"), ct);
            }
            catch (InvalidOperationException ex)
            {
                return ToolResult.Fail(ex.Message);
            }
        }

        using var scope = await session.BeginAgentAsync(ct);
        try
        {
            if (action == "focus")
            {
                await session.BringToFrontAsync();
                return ToolResult.Ok($"{Prefix(session)}Brought the browser window to the front. {PageVisibility(await session.VisibilityStateAsync())}");
            }
            if (action == "launch")
            {
                await session.BringToFrontAsync();
                return ToolResult.Ok(await DescribeAsync(session,
                    $"{Prefix(session)}Opened the browser window{(session.Headless ? " (headless: no display on this machine)" : "")}. " +
                    $"Profile: {session.ProfileDir}. {PageVisibility(await session.VisibilityStateAsync())}", ctx.Config.MaxToolOutput));
            }
            if (action == "screenshot") return await ScreenshotAsync(session, args);
            if (action == "console")
            {
                var level = Args.Optional(args, "level");
                var limit = Math.Clamp(Args.Int(args, "limit") ?? 50, 1, BrowserConsole.MaxLimit);
                return ToolResult.Ok(Text.Truncate($"{Prefix(session)}{session.DescribeConsole(level, limit)}", ctx.Config.MaxToolOutput));
            }
            if (action == "viewport")
            {
                var viewport = BrowserViewport.Validate(
                    Args.Int(args, "width"), Args.Int(args, "height"), Args.Bool(args, "mobile"), Args.Double(args, "device_scale_factor") ?? 1);
                var report = await session.SetViewportAsync(viewport, ct);
                return ToolResult.Ok(Text.Truncate($"{Prefix(session)}{report}", ctx.Config.MaxToolOutput));
            }
            return ToolResult.Ok(await RunAsync(session, action, args, ctx.Cwd, ctx.Config.MaxToolOutput, ct));
        }
        catch (PlaywrightException ex) when (ex.Message.Contains("Timeout", StringComparison.OrdinalIgnoreCase))
        {
            return ToolResult.Fail($"{Prefix(session)}{Text.FirstLine(ex.Message, 300)} The element may be hidden or covered; take a new snapshot and try again.");
        }
        catch (TimeoutException ex)
        {
            // Playwright surfaces a few waits (navigation, CDP calls) as a plain TimeoutException.
            return ToolResult.Fail($"{Prefix(session)}{Text.FirstLine(ex.Message, 300)} The page may be slow or unreachable; take a snapshot to see what loaded.");
        }
        catch (PlaywrightException ex)
        {
            return ToolResult.Fail($"{Prefix(session)}{Text.FirstLine(ex.Message, 400)}");
        }
        catch (ArgumentException ex)
        {
            return ToolResult.Fail(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return ToolResult.Fail($"{Prefix(session)}{Text.FirstLine(ex.Message, 300)}");
        }
    }

    private static string Prefix(BrowserSession session) => $"Browser: {session.EngineId}. ";
    private static string EnginePrefix(BrowserSession? session) => session is null ? "" : Prefix(session);

    /// <summary>The page's visibility, stated in the tool result: a hidden page runs no frames and stalls events.</summary>
    private static string PageVisibility(string? state) => state switch
    {
        "visible" => "Page visibility: visible.",
        "hidden" => "Page visibility: hidden (document.visibilityState = hidden: the window is minimized or not on a visible desktop; animation frames do not run, so page events and actionability checks stall until it is restored).",
        null => "Page visibility: unknown.",
        _ => $"Page visibility: {state}.",
    };

    private async Task<string> RunAsync(BrowserSession session, string action, JsonObject args, string cwd, int maxChars, CancellationToken ct)
    {
        var page = session.Page;
        string done;
        switch (action)
        {
            case "upload":
                done = await UploadAsync(session, args, cwd);
                break;
            case "navigate":
                await session.GotoAsync(Args.Required(args, "url"));
                done = "Navigated.";
                break;
            case "snapshot":
                done = "";
                break;
            case "click":
                done = await ClickAsync(session, args);
                break;
            case "hover":
            {
                var target = await TargetAsync(session, args, "hover");
                await target.HoverAsync();
                done = $"Hovered {Args.Required(args, "ref")}.";
                break;
            }
            case "type":
                done = await TypeAsync(session, args);
                break;
            case "select":
            {
                var target = await TargetAsync(session, args, "select");
                await target.SelectOptionAsync(Args.Required(args, "value"));
                done = $"Selected '{Args.Required(args, "value")}' in {Args.Required(args, "ref")}.";
                break;
            }
            case "press":
            {
                if (Args.Optional(args, "ref") is { Length: > 0 }) await (await TargetAsync(session, args, "press")).FocusAsync();
                var key = Args.Required(args, "key");
                await BrowserSession.PressKeyAsync(page, key);
                done = $"Pressed {key}.";
                break;
            }
            case "scroll":
                done = await ScrollAsync(session, args);
                break;
            case "wait":
                done = await WaitAsync(page, args, ct);
                break;
            case "back":
                await session.GoHistoryAsync(back: true);
                done = "Went back.";
                break;
            case "forward":
                await session.GoHistoryAsync(back: false);
                done = "Went forward.";
                break;
            case "reload":
                await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
                done = "Reloaded.";
                break;
            case "evaluate":
            {
                var result = await page.EvaluateAsync<JsonElement?>(Args.Required(args, "script"));
                var text = result?.ToString() ?? "undefined";
                // The script may log or throw where it is caught: report that console output with the result instead
                // of making the agent ask for it in a second call.
                var console = session.DrainConsoleNotes();
                if (console.Length > 0) text += "\n\n" + console;
                var saveTo = Args.Optional(args, "saveTo");
                if (!string.IsNullOrWhiteSpace(saveTo))
                {
                    File.WriteAllText(saveTo!, text);
                    return $"Evaluate result written to {saveTo} ({Text.HumanSize(text.Length)}).";
                }
                return Text.Truncate(text, maxChars);
            }
            case "tabs":
                return $"{Prefix(session)}\n{TabList(session)}";
            case "new_tab":
            {
                var fresh = await session.OpenTabAsync();
                if (Args.Optional(args, "url") is { Length: > 0 } url) await session.GotoAsync(url);
                done = $"Opened tab {session.Pages.IndexOf(fresh)}.";
                break;
            }
            case "switch_tab":
            {
                var pages = session.Pages;
                var index = Args.Int(args, "tab") ?? throw new ArgumentException("switch_tab needs the 'tab' number.");
                if (index < 0 || index >= pages.Count) throw new ArgumentException($"No tab {index}. {TabList(session)}");
                await session.ActivateAsync(pages[index]);
                done = $"Switched to tab {index}.";
                break;
            }
            case "close_tab":
            {
                var pages = session.Pages;
                var index = Args.Int(args, "tab") ?? pages.IndexOf(page);
                if (index < 0 || index >= pages.Count) throw new ArgumentException($"No tab {index}. {TabList(session)}");
                await pages[index].CloseAsync();
                // Closing the last tab closes the window (that is the point of not resurrecting it).
                if (pages.Count == 1) return $"{Prefix(session)}Closed the last tab; the browser window is closing.";
                await session.SettleActiveAsync();
                done = $"Closed tab {index}.";
                break;
            }
            default:
                throw new ArgumentException($"Unknown action '{action}'.");
        }

        await SettleAsync(session, ct);
        return await DescribeAsync(session, done, maxChars);
    }

    /// <summary>
    /// Attaches local files to a file field. The shapes pages use are covered in order of reliability: a real
    /// <c>&lt;input type=file&gt;</c> (hidden ones included — the files are set by path, so no OS dialog opens and
    /// there is no size limit), a button that opens the native picker (intercepted, so the user never gets a modal
    /// dialog on their desktop), a hidden input inside a drop zone, and finally a drop: a real browser drag on
    /// Chromium (the browser reads the paths itself) or, on engines without one, a small in-page rebuild.
    /// </summary>
    private static async Task<string> UploadAsync(BrowserSession session, JsonObject args, string cwd)
    {
        var files = BrowserUploads.Validate(BrowserUploads.Paths(args), cwd);
        var page = session.Page;
        var paths = files.Select(file => file.Path).ToList();
        var summary = string.Join(", ", files.Select(file => $"{file.Name} ({Text.HumanSize(file.Size)})"));

        ILocator? target = null;
        var reference = Args.Optional(args, "ref");
        if (reference is { Length: > 0 }) target = await TargetAsync(session, args, "upload");
        else
        {
            var input = page.Locator("input[type=file]").First;
            if (await input.CountAsync() > 0) target = input;
        }

        if (target is not null)
        {
            var kind = await target.EvaluateAsync<string>("el => el.tagName.toLowerCase() + ':' + ((el.type || '').toLowerCase())");
            if (kind.EndsWith(":file", StringComparison.Ordinal))
            {
                await target.SetInputFilesAsync(paths);
                return $"Attached {summary} to {reference ?? "the file input"} (handed over by path: no size limit).";
            }

            // A button (or label) that opens the OS file picker: intercept the chooser so no native dialog is left
            // open on the user's desktop, and fill it with the files.
            try
            {
                var chooser = await page.RunAndWaitForFileChooserAsync(
                    () => target.ClickAsync(),
                    new PageRunAndWaitForFileChooserOptions { Timeout = 5_000 });
                await chooser.SetFilesAsync(paths);
                return $"Clicked {reference} and attached {summary} through the file chooser (by path: no size limit).";
            }
            catch (TimeoutException)
            {
                // No chooser: the element is a drop zone (or the click did nothing), so continue with the drop.
            }

            // Most drop-zone libraries keep a hidden input inside the zone and forward the drop to it: filling that
            // input is the same as dropping, and it is path-based too.
            var inner = target.Locator("input[type=file]").First;
            if (await inner.CountAsync() > 0)
            {
                await inner.SetInputFilesAsync(paths);
                return $"Attached {summary} to the file input inside {reference} (handed over by path: no size limit).";
            }
        }

        var dropTarget = target ?? page.Locator("body").First;
        try
        {
            await dropTarget.ScrollIntoViewIfNeededAsync();
        }
        catch (PlaywrightException)
        {
            // Off-screen or detached: the fallbacks below report the real problem.
        }

        // A real browser drag: Chromium receives the file paths and reads them itself, so a large file never travels
        // through the debugging connection (sending it there is what used to break the connection).
        if (await dropTarget.BoundingBoxAsync(new LocatorBoundingBoxOptions { Timeout = 2_000 }) is { } box)
        {
            var x = box.X + box.Width / 2;
            var y = box.Y + box.Height / 2;
            if (await session.TryDropFilesAsync(page, x, y, paths, CancellationToken.None))
                return $"Dropped {summary} on {reference ?? "the page"} with a native drag: the browser was given the paths " +
                       "(no size limit, nothing sent through the debugging connection). Check the snapshot for the page's own confirmation.";
        }

        // Engines without a native file drag (Firefox over WebDriver BiDi): the files are rebuilt inside the page,
        // so their bytes do travel over the connection and are therefore kept small.
        var total = files.Sum(file => file.Size);
        if (total > BrowserUploads.EmbeddedDropBytes)
            throw new ArgumentException(
                $"This browser cannot drag files in natively, and rebuilding them in the page is limited to " +
                $"{Text.HumanSize(BrowserUploads.EmbeddedDropBytes)} (this upload is {Text.HumanSize(total)}). " +
                "Use a Chrome-family browser for large files, or point 'ref' at a file input / upload button instead.");
        var payload = new
        {
            files = files.Select(file => new
            {
                name = file.Name,
                type = file.Mime,
                base64 = Convert.ToBase64String(File.ReadAllBytes(file.Path)),
            }).ToArray(),
        };
        var count = await dropTarget.EvaluateAsync<int>(BrowserUploads.DropScript, payload);
        if (count == 0) throw new ArgumentException($"The page rejected the dropped files ({summary}). Take a snapshot and look for a file input or an upload button.");
        return $"Dropped {summary} on {reference ?? "the page"} by rebuilding the files inside the page ({count} file(s)); " +
               "check the snapshot for the page's own confirmation (a drop zone that listens only to its own handlers ignores it).";
    }

    private async Task<ToolResult> ScreenshotAsync(BrowserSession session, JsonObject args)
    {
        if (saveImage is null) return ToolResult.Fail("Screenshots are not available in this setup.");
        var page = session.Page;
        var note = "";
        Clip? clip = null;
        var fullPage = false;
        var quality = 75;
        if (Args.Optional(args, "ref") is { Length: > 0 })
        {
            var target = await TargetAsync(session, args, "screenshot");
            try { await target.ScrollIntoViewIfNeededAsync(); } catch (PlaywrightException) { }
            var box = await target.BoundingBoxAsync(new LocatorBoundingBoxOptions { Timeout = 2_000 });
            if (box is null) return ToolResult.Fail("Could not measure the element to screenshot.");
            clip = new Clip { X = box.X, Y = box.Y, Width = box.Width, Height = box.Height };
            quality = 80;
        }
        else if (Args.Bool(args, "full_page"))
        {
            fullPage = true;
            var height = await page.EvaluateAsync<int>("() => Math.ceil(document.documentElement.scrollHeight)");
            if (height > MaxShotHeight)
            {
                var width = await page.EvaluateAsync<int>("() => Math.ceil(document.documentElement.scrollWidth)");
                clip = new Clip { X = 0, Y = 0, Width = Math.Max(1, width), Height = MaxShotHeight };
                note = $" The page is {height}px tall; only the first {MaxShotHeight}px are shown.";
            }
        }

        var bytes = await page.ScreenshotAsync(new PageScreenshotOptions
        {
            Type = ScreenshotType.Jpeg,
            Quality = quality,
            FullPage = fullPage,
            Clip = clip,
        });
        var image = saveImage(bytes, "image/jpeg", $"browser-{DateTime.Now:yyyyMMdd-HHmmss}.jpg");
        var path = image.StoragePath;
        var saveTo = Args.Optional(args, "saveTo");
        if (!string.IsNullOrWhiteSpace(saveTo))
        {
            try
            {
                File.Copy(image.StoragePath, saveTo!, overwrite: true);
                path = saveTo!;
            }
            catch (Exception ex)
            {
                note += $" Could not save to '{saveTo}': {Text.FirstLine(ex.Message, 120)}.";
            }
        }
        var text = $"{Prefix(session)}Screenshot attached ({image.Size}).{note}\nPath: {path}\nURL: {page.Url}\nTitle: {await page.TitleAsync()}\n" +
                   "The window is visible to the user on the server's desktop; they may move it while you work.\n" +
                   "If you cannot see the image, use the snapshot action to read the page as text.";
        return ToolResult.WithImages(text, [image]);
    }

    private static async Task<ILocator> TargetAsync(BrowserSession session, JsonObject args, string verb)
    {
        var raw = Args.Required(args, "ref").Trim().Trim('[', ']');
        if (!RefPattern().IsMatch(raw)) throw new ArgumentException($"'{raw}' is not a ref. Refs look like e12 and come from the latest snapshot.");
        var locator = session.Page.Locator($"[data-sofia-ref=\"{raw}\"]").First;
        if (await locator.CountAsync() == 0)
            throw new ArgumentException($"Ref {raw} was not found ({verb}). The page changed — the user may have navigated — so run snapshot and use a fresh ref.");
        return locator;
    }

    /// <summary>
    /// Clicks a ref without waiting out Playwright's actionability gate on a page that never satisfies it.
    /// Real apps put toasts, backdrops and sticky bars over the target: the agent then waited the full 15 s and was
    /// told the element "may be hidden or covered" (reported 2026-11-25, session ses_1a2131ac1cedda07645), so it
    /// fell back to a JS click that skips hit testing.
    /// <para>
    /// Here the page is asked, in milliseconds, whether the pointer can reach the element at all. When nothing can
    /// (every sampled point is covered) the click is dispatched as a DOM click on the element, which is exactly what
    /// the agent was doing by hand, and the result names the blocker. When only the actionability *timing* fails
    /// (an element that never stops moving) the click is retried as a real forced pointer event, which does land.
    /// Elements the page itself disables or hides are never forced: that state is the answer, not an obstacle.
    /// </para>
    /// </summary>
    private static async Task<string> ClickAsync(BrowserSession session, JsonObject args)
    {
        var reference = Args.Required(args, "ref");
        var target = await TargetAsync(session, args, "click");
        if (Args.Bool(args, "force"))
        {
            // A forced *pointer* click: it skips the checks, but the browser still delivers the event to whatever
            // is on top of the element, so it is only the right tool for an element that is visible but unstable.
            await target.ClickAsync(new LocatorClickOptions { Force = true });
            return $"Clicked {reference} with a forced pointer click (Playwright's actionability checks were skipped on request). " +
                   "Check the snapshot for the effect: a covered, hidden or disabled element can swallow it.";
        }

        // A hidden page (the window is minimized) produces no animation frames, so Playwright's stability check would
        // wait out the whole 15 s timeout. Restore and raise the window first — that is what the agent wants when it
        // clicks — and only fail fast when the page stays hidden.
        if (await session.VisibilityStateAsync() == "hidden")
        {
            await session.BringToFrontAsync();
            if (await session.VisibilityStateAsync() == "hidden")
                throw new ArgumentException(
                    $"Ref {reference} cannot be clicked because the page is hidden (document.visibilityState = hidden) even after " +
                    "bringing the browser window to the front: the window is minimized or not on a visible desktop. " +
                    "Restore the window, then try again.");
        }

        try
        {
            await target.ScrollIntoViewIfNeededAsync();
        }
        catch (PlaywrightException)
        {
            // Off-screen or detached: the click below reports the real problem.
        }
        var preflight = await PreflightAsync(target);
        switch (preflight.Kind)
        {
            case ClickBlock.Disabled:
                throw new ArgumentException($"Ref {reference} is disabled ({preflight.Detail}), so the page itself does not accept the click. " +
                                            "Take a snapshot and look for the control that enables it.");
            case ClickBlock.Invisible:
                throw new ArgumentException($"Ref {reference} cannot be clicked: it {preflight.Detail}. Take a new snapshot — the page changed.");
            case ClickBlock.Covered:
                // Nothing of the element receives the pointer (a mask, a backdrop, pointer-events: none): a forced
                // pointer click would land on the mask, so dispatch the click on the element itself.
                await DomClickAsync(target);
                return $"Clicked {reference} with a DOM click, because {preflight.Detail}. " +
                       "The page's handler ran, but no real pointer event was delivered: check the snapshot, and clear the overlay if the click was meant for it.";
        }

        try
        {
            await target.ClickAsync();
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            switch (ClassifyClickBlock(ex.Message))
            {
                case ClickBlock.Covered:
                    // Nothing of the element receives the pointer (a full-screen mask, a dialog backdrop): a forced
                    // pointer click would land on the mask, so dispatch the click on the element itself.
                    await DomClickAsync(target);
                    return $"Clicked {reference} with a DOM click, because the pointer never reached it. " +
                           "The page's handler ran, but no real pointer event was delivered: check the snapshot.";
                case ClickBlock.Unstable:
                    await target.ClickAsync(new LocatorClickOptions { Force = true });
                    return $"Clicked {reference} with a forced pointer click: the element never stopped moving, so Playwright's stability check never passed. " +
                           "Check the snapshot for the effect.";
                case ClickBlock.Disabled:
                    throw new ArgumentException(
                        $"{Text.FirstLine(ex.Message, 240)} The element is disabled, so the page itself does not accept the click.");
                case ClickBlock.Invisible:
                    throw new ArgumentException(
                        $"{Text.FirstLine(ex.Message, 240)} The element is not visible: the page is hiding it, so there is nothing to click.");
                default:
                    // The page can become hidden mid-click (the user minimized the window): name that rather than
                    // reporting a generic timeout. Let Playwright's exception carry the rest when it is not that.
                    if (await session.VisibilityStateAsync() == "hidden")
                        throw new ArgumentException(
                            $"The click on {reference} timed out because the page is hidden (document.visibilityState = hidden): " +
                            "the browser window was minimized or left no visible desktop. Restore the window (focus) and try again.", ex);
                    throw;
            }
        }
        return $"Clicked {reference}.";
    }

    /// <summary>What Playwright names as the reason a click cannot proceed (as opposed to a slow or broken page).</summary>
    public enum ClickBlock
    {
        Unknown,
        /// <summary>Another element sits at the click point ("element intercepts pointer events").</summary>
        Covered,
        /// <summary>The element keeps moving ("element is not stable").</summary>
        Unstable,
        Disabled,
        Invisible,
        OutsideViewport,
    }

    public static ClickBlock ClassifyClickBlock(string message)
    {
        if (message.Contains("intercepts pointer events", StringComparison.OrdinalIgnoreCase)) return ClickBlock.Covered;
        if (message.Contains("not stable", StringComparison.OrdinalIgnoreCase)) return ClickBlock.Unstable;
        if (message.Contains("not enabled", StringComparison.OrdinalIgnoreCase)) return ClickBlock.Disabled;
        if (message.Contains("not visible", StringComparison.OrdinalIgnoreCase)) return ClickBlock.Invisible;
        if (message.Contains("outside of the viewport", StringComparison.OrdinalIgnoreCase)) return ClickBlock.OutsideViewport;
        return ClickBlock.Unknown;
    }

    /// <summary>
    /// Dispatches the click on the element itself (<c>HTMLElement.click()</c>): no pointer reaches it, but the
    /// page's own handlers do — the fallback an agent used to improvise with <c>evaluate</c>.
    /// </summary>
    private static async Task DomClickAsync(ILocator target) =>
        await target.EvaluateAsync("el => { el.click(); return true; }");

    /// <summary>
    /// Asks the page, in milliseconds, why a click cannot proceed: the page's own state (disabled, not rendered) or
    /// something on top of the element. Returns <see cref="ClickBlock.Unknown"/> when the click should be tried
    /// normally. Several points are sampled because Playwright clicks any free point of the element, not just the
    /// centre — a big row covered at its middle is still clickable at its edge, so this must not fall back there.
    /// </summary>
    private static async Task<(ClickBlock Kind, string Detail)> PreflightAsync(ILocator target)
    {
        string? report;
        try
        {
            report = await target.EvaluateAsync<string?>(PreflightScript);
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            return (ClickBlock.Unknown, "");
        }
        if (string.IsNullOrEmpty(report)) return (ClickBlock.Unknown, "");
        var separator = report.IndexOf('|');
        var kind = separator < 0 ? report : report[..separator];
        var detail = separator < 0 ? "" : report[(separator + 1)..];
        return kind switch
        {
            "blocked" => (ClickBlock.Disabled, detail),
            "hidden" => (ClickBlock.Invisible, detail),
            "covered" => (ClickBlock.Covered, detail),
            _ => (ClickBlock.Unknown, ""),
        };
    }

    /// <summary>
    /// Reports <c>disabled|…</c>, <c>hidden|…</c>, <c>covered|…</c> or null (try a normal click). Only the parts the
    /// page decides are reported: a moving element is Playwright's timing check, handled on the timeout path.
    /// </summary>
    private const string PreflightScript = """
el => {
  if (el.disabled === true || el.getAttribute('aria-disabled') === 'true')
    return 'blocked|it has the disabled attribute';
  const rect = el.getBoundingClientRect();
  if (!rect.width || !rect.height) return 'hidden|has no size';
  const style = getComputedStyle(el);
  if (style.display === 'none' || style.visibility === 'hidden')
    return 'hidden|is not rendered (display/visibility)';
  if (style.pointerEvents === 'none')
    return 'covered|it is transparent to the pointer (pointer-events: none)';
  if (el.getRootNode() !== document) return null;   // shadow tree: the answer would be a guess
  const describe = (node) => {
    let label = node.tagName.toLowerCase();
    if (node.id) label += '#' + node.id;
    const classes = (typeof node.className === 'string' ? node.className : '').trim().split(/\s+/).filter(Boolean).slice(0, 2);
    if (classes.length) label += '.' + classes.join('.');
    const text = (node.innerText || node.textContent || '').replace(/\s+/g, ' ').trim();
    if (text) label += ` "${text.slice(0, 60)}"`;
    return label;
  };
  // Centre first (Playwright's own first choice), then the corners of the middle half.
  const samples = [[0.5, 0.5], [0.25, 0.25], [0.75, 0.25], [0.25, 0.75], [0.75, 0.75]];
  let cover = null;
  let reachable = false;
  for (const [fx, fy] of samples) {
    const x = rect.left + rect.width * fx;
    const y = rect.top + rect.height * fy;
    if (x < 0 || y < 0 || x >= window.innerWidth || y >= window.innerHeight) continue;
    const top = document.elementFromPoint(x, y);
    if (!top) continue;
    if (top === el || el.contains(top) || top.contains(el)) { reachable = true; break; }
    if (!cover) cover = describe(top);
  }
  if (reachable) return null;
  // Off-screen (or nothing could be measured): let Playwright scroll and decide.
  if (!cover) return null;
  return 'covered|' + cover + ' covers every point that receives the pointer';
}
""";

    private static async Task<string> TypeAsync(BrowserSession session, JsonObject args)
    {
        var text = Args.Raw(args, "text") ?? throw new ArgumentException("type needs 'text'.");
        var page = session.Page;
        if (Args.Optional(args, "ref") is { Length: > 0 })
        {
            var target = await TargetAsync(session, args, "type");
            try
            {
                await target.FillAsync(text);
            }
            catch (PlaywrightException)
            {
                // Not a fillable element (custom editor): focus it and type key by key.
                await target.ClickAsync();
                await page.Keyboard.TypeAsync(text);
            }
        }
        else
        {
            await page.Keyboard.TypeAsync(text);
        }
        if (Args.Bool(args, "submit")) await page.Keyboard.PressAsync("Enter");
        return $"Typed {text.Length} characters{(Args.Bool(args, "submit") ? " and pressed Enter" : "")}.";
    }

    private static async Task<string> ScrollAsync(BrowserSession session, JsonObject args)
    {
        var page = session.Page;
        if (Args.Optional(args, "ref") is { Length: > 0 })
        {
            await (await TargetAsync(session, args, "scroll")).ScrollIntoViewIfNeededAsync();
            return "Scrolled the element into view.";
        }
        var direction = (Args.Optional(args, "direction") ?? "down").ToLowerInvariant();
        switch (direction)
        {
            case "top":
                await page.EvaluateAsync("() => window.scrollTo(0, 0)");
                break;
            case "bottom":
                await page.EvaluateAsync("() => window.scrollTo(0, document.documentElement.scrollHeight)");
                break;
            case "up":
            case "down":
            {
                var height = await page.EvaluateAsync<int>("() => window.innerHeight");
                var width = await page.EvaluateAsync<int>("() => window.innerWidth");
                var amount = Args.Int(args, "amount") ?? (int)(height * 0.8);
                await page.Mouse.MoveAsync(width / 2f, height / 2f);
                await page.Mouse.WheelAsync(0, direction == "up" ? -amount : amount);
                break;
            }
            default:
                throw new ArgumentException("direction must be up, down, top or bottom.");
        }
        return $"Scrolled {direction}.";
    }

    private static async Task<string> WaitAsync(IPage page, JsonObject args, CancellationToken ct)
    {
        if (Args.Optional(args, "text") is { Length: > 0 } text)
        {
            await page.GetByText(text).First.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
            return $"Text \"{Text.FirstLine(text, 60)}\" appeared.";
        }
        var seconds = Math.Clamp(Args.Int(args, "seconds") ?? 2, 1, 30);
        await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
        return $"Waited {seconds}s.";
    }

    /// <summary>Lets a click or navigation take effect (new page, redirects, rendering) before the page is read again.</summary>
    private static async Task SettleAsync(BrowserSession session, CancellationToken ct)
    {
        await Task.Delay(350, ct);
        try
        {
            await session.Page.WaitForLoadStateAsync(LoadState.Load, new PageWaitForLoadStateOptions { Timeout = 5_000 });
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            // Slow page: read what is there.
        }
        await Task.Delay(150, ct);
    }

    private static string TabList(BrowserSession session)
    {
        var pages = session.Pages;
        var sb = new StringBuilder();
        for (var i = 0; i < pages.Count; i++)
            sb.Append(i).Append(pages[i] == session.Page ? " *" : "  ").Append(' ').AppendLine(pages[i].Url);
        return sb.ToString().TrimEnd();
    }

    private static async Task<string> DescribeAsync(BrowserSession session, string done, int maxChars)
    {
        var page = session.Page;
        var sb = new StringBuilder();
        if (done.Length > 0) sb.AppendLine(done);
        var notes = session.DrainNotes();
        if (notes.Length > 0) sb.AppendLine(notes);
        var console = session.DrainConsoleNotes();
        if (console.Length > 0) sb.AppendLine(console);
        if (session.ViewportNote is { Length: > 0 } viewportNote) sb.AppendLine(viewportNote);
        sb.AppendLine($"Browser: {session.EngineId}{(session.Headless ? " (headless, no window)" : " (window on the server's desktop)")}");
        sb.AppendLine($"URL: {page.Url}");
        sb.AppendLine($"Title: {await page.TitleAsync()}");
        if (session.Pages.Count > 1) sb.AppendLine($"Tabs: {session.Pages.Count} (use the tabs action)");
        sb.AppendLine();
        sb.Append(await page.EvaluateAsync<string>(SnapshotScript));
        return Text.Truncate(sb.ToString(), maxChars);
    }

    [GeneratedRegex(@"^e\d+$")]
    private static partial Regex RefPattern();

    // Walks the visible DOM, tags interactive elements with data-sofia-ref and returns a compact outline.
    private const string SnapshotScript = """
() => {
  const SKIP = new Set(['SCRIPT', 'STYLE', 'NOSCRIPT', 'TEMPLATE', 'HEAD', 'META', 'LINK', 'SVG', 'CANVAS']);
  const INTERACTIVE = 'a[href],button,input:not([type=hidden]),select,textarea,summary,[role=button],[role=link],[role=checkbox],[role=radio],[role=tab],[role=menuitem],[role=switch],[role=option],[role=combobox],[role=textbox],[role=searchbox],[contenteditable=""],[contenteditable=true],[onclick]';
  const MAX_CHARS = 16000;
  document.querySelectorAll('[data-sofia-ref]').forEach(e => e.removeAttribute('data-sofia-ref'));
  const lines = [];
  let count = 0, chars = 0, truncated = false, last = '';
  const clean = (s, max = 160) => {
    s = (s || '').replace(/\s+/g, ' ').trim();
    return s.length > max ? s.slice(0, max) + '…' : s;
  };
  const emit = (line) => {
    if (!line || line === last) return;
    last = line;
    chars += line.length + 1;
    if (chars > MAX_CHARS) { truncated = true; return; }
    lines.push(line);
  };
  const visible = (el) => {
    const st = getComputedStyle(el);
    if (st.display === 'contents') return true;
    if (st.display === 'none' || st.visibility === 'hidden') return false;
    const r = el.getBoundingClientRect();
    return r.width > 0 && r.height > 0;
  };
  const roleOf = (el) => {
    const explicit = el.getAttribute('role');
    if (explicit) return explicit;
    const tag = el.tagName.toLowerCase();
    if (tag === 'a') return 'link';
    if (tag === 'button' || tag === 'summary') return 'button';
    if (tag === 'select') return 'combobox';
    if (tag === 'textarea') return 'textbox';
    if (tag === 'input') {
      const t = (el.type || 'text').toLowerCase();
      if (['checkbox', 'radio'].includes(t)) return t;
      if (['button', 'submit', 'reset', 'image'].includes(t)) return 'button';
      if (t === 'range') return 'slider';
      if (t === 'file') return 'file-input';
      return t === 'search' ? 'searchbox' : 'textbox';
    }
    return el.isContentEditable ? 'textbox' : 'clickable';
  };
  const nameOf = (el) => {
    const aria = el.getAttribute('aria-label');
    if (aria) return aria;
    const by = el.getAttribute('aria-labelledby');
    if (by) {
      const t = by.split(/\s+/).map(id => document.getElementById(id)?.textContent || '').join(' ');
      if (t.trim()) return t;
    }
    if (el.labels && el.labels.length) return [...el.labels].map(l => l.textContent).join(' ');
    const tag = el.tagName.toLowerCase();
    if (tag === 'input' && ['button', 'submit', 'reset'].includes(el.type)) return el.value;
    return el.innerText || el.textContent || el.getAttribute('alt') || el.getAttribute('title') || el.getAttribute('placeholder') || el.getAttribute('name') || '';
  };
  const describe = (el) => {
    const ref = 'e' + (++count);
    el.setAttribute('data-sofia-ref', ref);
    const tag = el.tagName.toLowerCase();
    let line = `[${ref}] ${roleOf(el)}`;
    const name = clean(nameOf(el), 100);
    if (name) line += ` "${name}"`;
    if (tag === 'a' && el.href) line += ` -> ${clean(el.href, 120)}`;
    if (tag === 'input' || tag === 'textarea') {
      const t = (el.type || 'text').toLowerCase();
      if (['checkbox', 'radio'].includes(t)) line += el.checked ? ' [checked]' : ' [unchecked]';
      else if (t === 'password') line += el.value ? ' value="••••"' : '';
      else if (t === 'file') {
        const accept = el.getAttribute('accept');
        if (accept) line += ` accept="${clean(accept, 60)}"`;
        if (el.multiple) line += ' [multiple]';
        if (el.files && el.files.length)
          line += ` [${el.files.length} file(s): ${[...el.files].slice(0, 3).map(f => clean(f.name, 40)).join(', ')}]`;
      }
      else if (el.value) line += ` value="${clean(el.value, 80)}"`;
      if (el.placeholder && !name.includes(el.placeholder)) line += ` placeholder="${clean(el.placeholder, 40)}"`;
    }
    if (tag === 'select') {
      const opts = [...el.options].slice(0, 20).map(o => (o.selected ? '*' : '') + clean(o.textContent, 40));
      line += ` options: ${opts.join(' | ')}`;
    }
    if (el.disabled) line += ' [disabled]';
    const expanded = el.getAttribute('aria-expanded');
    if (expanded) line += expanded === 'true' ? ' [expanded]' : ' [collapsed]';
    if (el.getAttribute('aria-selected') === 'true' || el.getAttribute('aria-current')) line += ' [current]';
    return line;
  };
  const walk = (node) => {
    if (truncated) return;
    if (node.nodeType === 3) { emit(clean(node.textContent, 300)); return; }
    if (node.nodeType !== 1) return;
    const el = node;
    if (SKIP.has(el.tagName.toUpperCase()) || el.getAttribute('aria-hidden') === 'true' || !visible(el)) return;
    const tag = el.tagName.toLowerCase();
    if (tag === 'iframe' || tag === 'frame') { emit(`[iframe ${clean(el.src, 80)}] (content not shown)`); return; }
    if (el.matches(INTERACTIVE)) { emit(describe(el)); return; }
    const heading = /^h([1-6])$/.exec(tag);
    if (heading && !el.querySelector(INTERACTIVE)) { emit('#'.repeat(+heading[1]) + ' ' + clean(el.innerText, 200)); return; }
    if (el.shadowRoot) for (const c of el.shadowRoot.childNodes) walk(c);
    for (const c of el.childNodes) walk(c);
  };
  walk(document.body);
  const maxScroll = Math.max(0, document.documentElement.scrollHeight - window.innerHeight);
  const head = `Viewport ${window.innerWidth}x${window.innerHeight}, scrolled ${Math.round(window.scrollY)} of ${Math.round(maxScroll)}px.`;
  return head + '\n' + (lines.join('\n') || '(the page has no visible content)') +
    (truncated ? '\n… snapshot truncated: scroll down or interact to see more.' : '');
}
""";
}
