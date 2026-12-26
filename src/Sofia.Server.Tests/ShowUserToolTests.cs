using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Sofia.Server.Agent;
using Sofia.Server.Api;
using Sofia.Server.Domain;
using Sofia.Server.Infrastructure;
using Sofia.Server.Tools;

namespace Sofia.Server.Tests;

public sealed class ShowUserToolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sofia-show-" + Guid.NewGuid().ToString("N"));
    private readonly string _project;
    private readonly SofiaOptions _options;
    private readonly ShowStore _store;
    private readonly ShowUserTool _tool;

    public ShowUserToolTests()
    {
        _project = Path.Combine(_root, "project");
        Directory.CreateDirectory(_project);
        _options = new SofiaOptions { DataDir = Path.Combine(_root, "data") };
        _options.EnsureDirectories();
        _store = new ShowStore(_options);
        _tool = new ShowUserTool(_store);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* temp cleanup */ }
    }

    private ToolContext Context(ToolCall? call = null) => new()
    {
        Session = null!,
        Workspace = new Workspace { Id = "ws_test", Name = "Test", Path = _project, Kind = "folder" },
        Cwd = _project,
        Message = null!,
        Call = call ?? new ToolCall { Id = "call_test", Name = "show_user" },
        Config = null!,
        Changes = null!,
        Host = null!,
    };

    private string WriteFile(string relative, byte[] bytes)
    {
        var path = Path.Combine(_project, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string WriteText(string relative, string text) => WriteFile(relative, Encoding.UTF8.GetBytes(text));

    [Fact]
    public void ToolContractIsAdvertisedToTheModel()
    {
        Assert.Equal("show_user", _tool.Name);
        Assert.Equal(ToolKind.Interactive, _tool.Kind);
        var props = _tool.Parameters["properties"]!.AsObject();
        foreach (var name in new[] { "path", "url", "html", "items", "title", "caption" })
            Assert.True(props.ContainsKey(name), $"missing schema property {name}");
        Assert.Contains("popup", _tool.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("filmstrip", _tool.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(".txt", _tool.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Markdown", _tool.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("show_user", Agents.Get("build").Tools);
        Assert.Contains("show_user", Agents.Get("plan").Tools);
    }

    [Fact]
    public async Task ShowsLocalImageAndRecordsShownOnTheCall()
    {
        var png = PngEncoder.EncodeBgra(2, 2, new byte[2 * 2 * 4]);
        var path = WriteFile("chart.png", png);
        var call = new ToolCall { Id = "call_1", Name = "show_user" };
        var result = await _tool.ExecuteAsync(Context(call),
            Args.Parse("""{"path":"chart.png","title":"Quarterly chart","caption":"Q4 revenue"}"""), CancellationToken.None);

        Assert.False(result.IsError, result.Output);
        var item = Assert.Single(call.Shown!);
        Assert.Equal("image", item.Kind);
        Assert.Equal("image/png", item.Mime);
        Assert.Equal("Quarterly chart", item.Title);
        Assert.Equal("Q4 revenue", item.Caption);
        Assert.Equal("chart.png", item.Name);
        Assert.Equal(png.Length, item.Bytes);
        Assert.Equal($"/api/show/{item.Id}/content", item.Url);
        Assert.Equal(Path.GetFullPath(path), item.SourcePath);
        Assert.Matches("^show_[a-z0-9]+$", item.Id);
        Assert.Contains("Presented 1 item", result.Output);

        // Metadata is persisted with the hidden serving fields intact, so the endpoint can serve it after a restart.
        var stored = _store.Find(item.Id);
        Assert.NotNull(stored);
        Assert.Equal(Path.GetFullPath(path), stored!.SourcePath);
        Assert.Equal("image", stored.Kind);
    }

    [Fact]
    public async Task ShowsVideoHtmlAndInlineHtmlWithTheRightUrls()
    {
        WriteFile("clip.mp4", [0, 0, 0, 24, 102, 116, 121, 112]);
        WriteText("sub/page.html", "<link rel=\"stylesheet\" href=\"../styles/site.css\"><h1>Demo</h1>");
        var call = new ToolCall { Id = "call_2", Name = "show_user" };
        var result = await _tool.ExecuteAsync(Context(call), Args.Parse("""
            {"items":[
              {"path":"clip.mp4","title":"Clip"},
              {"path":"sub/page.html","caption":"Local page"},
              {"html":"<!doctype html><h1>Inline</h1>","title":"Inline page"}
            ]}
            """), CancellationToken.None);

        Assert.False(result.IsError, result.Output);
        Assert.Equal(3, call.Shown!.Count);
        var video = call.Shown[0];
        Assert.Equal("video", video.Kind);
        Assert.Equal("video/mp4", video.Mime);
        Assert.Equal($"/api/show/{video.Id}/content", video.Url);

        var page = call.Shown[1];
        Assert.Equal("html", page.Kind);
        Assert.Equal("text/html; charset=utf-8", page.Mime);
        Assert.Equal($"/api/show/{page.Id}/asset/sub/page.html", page.Url);
        Assert.Equal(Path.GetFullPath(_project), page.RootDir);
        Assert.Equal("Local page", page.Caption);

        var inline = call.Shown[2];
        Assert.Equal("html", inline.Kind);
        Assert.Equal($"/api/show/{inline.Id}/asset/{inline.Id}.html", inline.Url);
        Assert.Equal(_options.ShowDir, inline.RootDir);
        Assert.Equal("<!doctype html><h1>Inline</h1>", File.ReadAllText(inline.SourcePath!));
    }

    [Fact]
    public async Task ShowsTextAndMarkdownFilesWithTheRightKinds()
    {
        WriteText("notes.txt", "Plain text line 1\nPlain text line 2");
        WriteText("guide.md", "# Guide\n\n- item one\n- item two");
        WriteText("alias.markdown", "# Alias");
        var call = new ToolCall { Id = "call_docs", Name = "show_user" };
        var result = await _tool.ExecuteAsync(Context(call), Args.Parse("""
            {"items":[
              {"path":"notes.txt","title":"Notes"},
              {"path":"guide.md","title":"Guide"},
              {"path":"alias.markdown","title":"Alias"}
            ]}
            """), CancellationToken.None);

        Assert.False(result.IsError, result.Output);
        Assert.Equal(3, call.Shown!.Count);
        var notes = call.Shown[0];
        Assert.Equal("text", notes.Kind);
        Assert.Equal("text/plain; charset=utf-8", notes.Mime);
        Assert.Equal($"/api/show/{notes.Id}/content", notes.Url);
        Assert.Equal("Notes", notes.Title);

        var guide = call.Shown[1];
        Assert.Equal("markdown", guide.Kind);
        Assert.Equal("text/markdown; charset=utf-8", guide.Mime);
        Assert.Equal($"/api/show/{guide.Id}/content", guide.Url);
        Assert.Equal("guide.md", guide.Name);

        var alias = call.Shown[2];
        Assert.Equal("markdown", alias.Kind);
        Assert.Equal("text/markdown; charset=utf-8", alias.Mime);
    }

    [Fact]
    public async Task UrlItemsValidateHttpAndUseAReadableDefaultTitle()
    {
        var call = new ToolCall { Id = "call_url", Name = "show_user" };
        var result = await _tool.ExecuteAsync(Context(call), Args.Parse("""{"url":"https://example.com/demo?x=1"}"""), CancellationToken.None);

        Assert.False(result.IsError, result.Output);
        var item = Assert.Single(call.Shown!);
        Assert.Equal("url", item.Kind);
        Assert.Equal("https://example.com/demo?x=1", item.Url);
        Assert.Equal("https://example.com/demo?x=1", item.ExternalUrl);
        Assert.Equal("example.com/demo", item.Title);
        Assert.Equal("example.com", item.Name);

        var badCall = new ToolCall { Id = "call_badurl", Name = "show_user" };
        var bad = await _tool.ExecuteAsync(Context(badCall), Args.Parse("""{"url":"file:///etc/passwd"}"""), CancellationToken.None);
        Assert.True(bad.IsError);
        Assert.Contains("absolute http(s) URL", bad.Output);
        Assert.Null(badCall.Shown);
    }

    [Fact]
    public async Task RejectsMissingUnsupportedAndAmbiguousSources()
    {
        WriteText("data.bin", "hello");
        var missingCall = new ToolCall { Id = "c1", Name = "show_user" };
        var missing = await _tool.ExecuteAsync(Context(missingCall), Args.Parse("""{"path":"nope.png"}"""), CancellationToken.None);
        Assert.True(missing.IsError);
        Assert.Contains("File not found", missing.Output);
        Assert.Null(missingCall.Shown);

        var unsupported = await _tool.ExecuteAsync(Context(), Args.Parse("""{"path":"data.bin"}"""), CancellationToken.None);
        Assert.True(unsupported.IsError);
        Assert.Contains("Unsupported file type", unsupported.Output);

        var ambiguous = await _tool.ExecuteAsync(Context(), Args.Parse("""{"path":"data.bin","url":"https://example.com"}"""), CancellationToken.None);
        Assert.True(ambiguous.IsError);
        Assert.Contains("only one", ambiguous.Output);

        var empty = await _tool.ExecuteAsync(Context(), Args.Parse("{}"), CancellationToken.None);
        Assert.True(empty.IsError);
        Assert.Contains("Provide one of", empty.Output);
    }

    [Fact]
    public async Task AGalleryIsValidatedBeforeAnythingIsStored()
    {
        var png = PngEncoder.EncodeBgra(1, 1, new byte[1 * 1 * 4]);
        WriteFile("a.png", png);
        var failedCall = new ToolCall { Id = "g1", Name = "show_user" };
        var failed = await _tool.ExecuteAsync(Context(failedCall),
            Args.Parse("""{"items":[{"path":"a.png"},{"path":"missing.png"}]}"""), CancellationToken.None);

        Assert.True(failed.IsError);
        Assert.Contains("missing.png", failed.Output);
        Assert.Null(failedCall.Shown);
        Assert.False(Directory.Exists(_options.ShowDir) && Directory.EnumerateFiles(_options.ShowDir, "*.json").Any());

        var okCall = new ToolCall { Id = "g2", Name = "show_user" };
        var ok = await _tool.ExecuteAsync(Context(okCall),
            Args.Parse("""{"items":[{"path":"a.png","title":"One"},{"path":"a.png","title":"Two"}]}"""), CancellationToken.None);
        Assert.False(ok.IsError, ok.Output);
        var shown = okCall.Shown!;
        Assert.Equal(new[] { "One", "Two" }, shown.Select(s => s.Title));
        Assert.NotEqual(shown[0].Id, shown[1].Id);

        var tooMany = new StringBuilder("{\"items\":[");
        for (var i = 0; i < 13; i++) tooMany.Append(i == 0 ? "{\"path\":\"a.png\"}" : ",{\"path\":\"a.png\"}");
        tooMany.Append("]}");
        var many = await _tool.ExecuteAsync(Context(), Args.Parse(tooMany.ToString()), CancellationToken.None);
        Assert.True(many.IsError);
        Assert.Contains("at most 12", many.Output);
    }

    [Fact]
    public void ResolveAssetStaysInsideTheRoot()
    {
        WriteText("sub/site.css", "body{}");
        WriteText("secret.txt", "secret");
        var item = new ShowItem { Id = "show_x", Kind = "html", RootDir = _project };
        Assert.Equal(Path.Combine(_project, "sub", "site.css"), ShowEndpoints.ResolveAsset(item, "sub/site.css"));
        Assert.Null(ShowEndpoints.ResolveAsset(item, "../secret.txt"));
        Assert.Null(ShowEndpoints.ResolveAsset(item, "sub/../../secret.txt"));
        Assert.Null(ShowEndpoints.ResolveAsset(item, "missing.css"));
        Assert.Null(ShowEndpoints.ResolveAsset(item, "bad\0name"));
        Assert.Null(ShowEndpoints.ResolveAsset(new ShowItem { Id = "show_y" }, "sub/site.css"));
        Assert.Equal("text/css", ShowEndpoints.ContentTypeFor("site.css"));
    }
}

/// <summary>
/// Scripted OpenAI-compatible endpoint: asks for a show_user gallery (SHOW1) and answers Done once the tool result
/// is in the history. Keeps every request body so the test can assert what the model actually saw.
/// </summary>
internal sealed class ShowLlmHandler : HttpMessageHandler
{
    public static readonly System.Collections.Concurrent.ConcurrentQueue<string> Bodies = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri!.ToString();
        if (!url.StartsWith("http://show.llm/", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);
        if (url.EndsWith("/models", StringComparison.Ordinal))
            return Json("""{"data":[{"id":"fake-model","context_length":16384}]}""");
        var body = await request.Content!.ReadAsStringAsync(ct);
        Bodies.Enqueue(body);
        if (body.Contains("\"role\":\"tool\"", StringComparison.Ordinal)) return Sse(Text("Done"));
        if (body.Contains("SHOW_DOCS", StringComparison.Ordinal))
            return Sse(ToolCall("call_show_docs", """
                {"items":[
                  {"path":"notes.txt","title":"Notes"},
                  {"path":"guide.md","title":"Guide"}
                ]}
                """));
        return Sse(ToolCall("call_show", """
            {"items":[
              {"path":"chart.png","title":"Quarterly chart","caption":"Q4 revenue"},
              {"path":"page.html","caption":"Demo page"},
              {"path":"clip.mp4","title":"Clip"}
            ]}
            """));
    }

    private static string[] ToolCall(string id, string arguments)
    {
        string Chunk(Dictionary<string, object?> call) => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["choices"] = new object[] { new Dictionary<string, object?> { ["index"] = 0, ["delta"] = new Dictionary<string, object?> { ["tool_calls"] = new object[] { call } } } },
        });
        var first = Chunk(new Dictionary<string, object?>
        {
            ["index"] = 0,
            ["id"] = id,
            ["function"] = new Dictionary<string, object?> { ["name"] = "show_user", ["arguments"] = "" },
        });
        var second = Chunk(new Dictionary<string, object?>
        {
            ["index"] = 0,
            ["function"] = new Dictionary<string, object?> { ["arguments"] = arguments },
        });
        return [first, second, """{"choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}"""];
    }

    private static string[] Text(string text) =>
    [
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["choices"] = new object[] { new Dictionary<string, object?> { ["index"] = 0, ["delta"] = new Dictionary<string, object?> { ["content"] = text } } },
        }),
        """{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""",
    ];

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Sse(string[] chunks)
    {
        var sse = string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n";
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
    }
}

public sealed class ShowToolEndToEndTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "sofia-show-e2e-" + Guid.NewGuid().ToString("N"));
    private readonly string _project;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly byte[] _png = PngEncoder.EncodeBgra(2, 2, new byte[2 * 2 * 4]);

    public ShowToolEndToEndTests()
    {
        _project = Path.Combine(_home, "project");
        Directory.CreateDirectory(Path.Combine(_project, "styles"));
        File.WriteAllBytes(Path.Combine(_project, "chart.png"), _png);
        File.WriteAllText(Path.Combine(_project, "page.html"),
            "<!doctype html><link rel=\"stylesheet\" href=\"styles/site.css\"><h1>Demo</h1>");
        File.WriteAllText(Path.Combine(_project, "styles", "site.css"), "h1{color:#a9744f}");
        File.WriteAllBytes(Path.Combine(_project, "clip.mp4"), [0, 0, 0, 24, 102, 116, 121, 112, 1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(_project, "notes.txt"), "Plain text line 1\nPlain text line 2");
        File.WriteAllText(Path.Combine(_project, "guide.md"), "# Guide\n\n- item one\n\n| A | B |\n| - | - |\n| 1 | 2 |");
        File.WriteAllText(Path.Combine(_home, "secret.txt"), "top secret");
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Sofia:DataDir", Path.Combine(_home, "data"))
            .ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter, LoopbackStartupFilter>();
                services.AddHttpClient("llm").ConfigurePrimaryHttpMessageHandler(() => new ShowLlmHandler());
                services.AddHttpClient("probe").ConfigurePrimaryHttpMessageHandler(() => new ShowLlmHandler());
            }));
    }

    public void Dispose()
    {
        _factory.Dispose();
        try { Directory.Delete(_home, true); } catch { /* temp cleanup */ }
    }

    [Fact]
    public async Task AgentCallShowsItemsServesThemSafelyAndPersistsReopenData()
    {
        ShowLlmHandler.Bodies.Clear();
        var http = _factory.CreateClient();
        var provider = await Post(http, "/api/providers", new { name = "Show", type = "openai", baseUrl = "http://show.llm/v1", apiKey = "test" });
        var modelId = $"{provider.GetProperty("id").GetString()}/fake-model";
        var workspace = await Post(http, "/api/workspaces", new { kind = "folder", path = _project });
        var sessionId = workspace.GetProperty("conversations")[0].GetProperty("id").GetString()!;
        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text = "SHOW1 present the report", modelId, permissionMode = "ask" });

        var session = await WaitFor(http, sessionId, s =>
            s.GetProperty("status").GetString() == "idle" && DoneCount(s) >= 1);

        // Interactive tool: no approval card, success, and the items are persisted in the session DTO.
        Assert.DoesNotContain(Messages(session), m => m.TryGetProperty("permission", out _));
        var call = Messages(session)
            .Where(m => m.TryGetProperty("toolCalls", out _))
            .SelectMany(m => m.GetProperty("toolCalls").EnumerateArray())
            .Single(t => t.GetProperty("name").GetString() == "show_user");
        Assert.Equal("success", call.GetProperty("status").GetString());
        var shown = call.GetProperty("shown").EnumerateArray().ToList();
        Assert.Equal(3, shown.Count);
        Assert.Equal("Quarterly chart", shown[0].GetProperty("title").GetString());
        Assert.Equal("image", shown[0].GetProperty("kind").GetString());
        Assert.Equal("html", shown[1].GetProperty("kind").GetString());
        var pageUrl = shown[1].GetProperty("url").GetString()!;
        Assert.EndsWith("/asset/page.html", pageUrl);
        // Serving internals must stay off the wire.
        foreach (var hidden in new[] { "sourcePath", "rootDir", "externalUrl" })
            Assert.False(shown[0].TryGetProperty(hidden, out _), $"{hidden} leaked to the UI DTO");

        var modelSaw = ShowLlmHandler.Bodies.First(b => b.Contains("\"role\":\"tool\"", StringComparison.Ordinal));
        Assert.Contains("Presented 3 items", modelSaw);

        // Image bytes + MIME + nosniff.
        var imageUrl = shown[0].GetProperty("url").GetString()!;
        using var imageResponse = await http.GetAsync(imageUrl);
        Assert.Equal(HttpStatusCode.OK, imageResponse.StatusCode);
        Assert.Equal("image/png", imageResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal(_png, await imageResponse.Content.ReadAsByteArrayAsync());
        Assert.True(imageResponse.Headers.TryGetValues("X-Content-Type-Options", out var nosniff) && nosniff.Contains("nosniff"));

        // Download disposition only when asked.
        using var download = await http.GetAsync(imageUrl + "?download=1");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Contains("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("chart.png", download.Content.Headers.ContentDisposition?.FileNameStar ?? download.Content.Headers.ContentDisposition?.FileName?.Trim('"'));

        // Range support for video.
        using var rangeRequest = new HttpRequestMessage(HttpMethod.Get, shown[2].GetProperty("url").GetString());
        rangeRequest.Headers.Range = new RangeHeaderValue(0, 3);
        using var rangeResponse = await http.SendAsync(rangeRequest);
        Assert.Equal(HttpStatusCode.PartialContent, rangeResponse.StatusCode);
        Assert.Equal(new byte[] { 0, 0, 0, 24 }, await rangeResponse.Content.ReadAsByteArrayAsync());

        // HTML entry is served under its relative URL with the sandbox CSP and no same-origin token.
        using var page = await http.GetAsync(pageUrl);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("text/html", page.Content.Headers.ContentType?.MediaType);
        Assert.Contains("<h1>Demo</h1>", await page.Content.ReadAsStringAsync());
        Assert.True(page.Headers.TryGetValues("Content-Security-Policy", out var csp));
        Assert.Equal(ShowEndpoints.SandboxCsp, csp.Single());
        Assert.Contains("sandbox", ShowEndpoints.SandboxCsp);
        Assert.DoesNotContain("allow-same-origin", ShowEndpoints.SandboxCsp);

        // Relative asset resolves inside the workspace root.
        var assetUrl = pageUrl[..pageUrl.LastIndexOf("/page.html", StringComparison.Ordinal)] + "/styles/site.css";
        using var css = await http.GetAsync(assetUrl);
        Assert.Equal(HttpStatusCode.OK, css.StatusCode);
        Assert.Equal("text/css", css.Content.Headers.ContentType?.MediaType);
        Assert.Equal("h1{color:#a9744f}", await css.Content.ReadAsStringAsync());

        // Traversal and unknown ids are blocked.
        var traversal = pageUrl[..pageUrl.LastIndexOf("/page.html", StringComparison.Ordinal)] + "/..%2Fsecret.txt";
        using var escaped = await http.GetAsync(traversal);
        Assert.Equal(HttpStatusCode.NotFound, escaped.StatusCode);
        using var missing = await http.GetAsync("/api/show/show_missing/content");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        // Re-fetching the session (e.g. after reloading the UI) still yields the reopen buttons' data.
        var reloaded = await http.GetFromJsonAsync<JsonElement>($"/api/sessions/{sessionId}");
        var reloadedCall = Messages(reloaded)
            .Where(m => m.TryGetProperty("toolCalls", out _))
            .SelectMany(m => m.GetProperty("toolCalls").EnumerateArray())
            .Single(t => t.GetProperty("name").GetString() == "show_user");
        Assert.Equal(3, reloadedCall.GetProperty("shown").GetArrayLength());
    }

    [Fact]
    public async Task AgentCallShowsTextAndMarkdownDocuments()
    {
        ShowLlmHandler.Bodies.Clear();
        var http = _factory.CreateClient();
        var provider = await Post(http, "/api/providers", new { name = "Show Docs", type = "openai", baseUrl = "http://show.llm/v1", apiKey = "test" });
        var modelId = $"{provider.GetProperty("id").GetString()}/fake-model";
        var workspace = await Post(http, "/api/workspaces", new { kind = "folder", path = _project });
        var sessionId = workspace.GetProperty("conversations")[0].GetProperty("id").GetString()!;
        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text = "SHOW_DOCS show the notes", modelId, permissionMode = "ask" });

        var session = await WaitFor(http, sessionId, s =>
            s.GetProperty("status").GetString() == "idle" && DoneCount(s) >= 1);
        var call = Messages(session)
            .Where(m => m.TryGetProperty("toolCalls", out _))
            .SelectMany(m => m.GetProperty("toolCalls").EnumerateArray())
            .Single(t => t.GetProperty("name").GetString() == "show_user");
        var shown = call.GetProperty("shown").EnumerateArray().ToList();
        Assert.Equal(2, shown.Count);
        Assert.Equal("text", shown[0].GetProperty("kind").GetString());
        Assert.Equal("markdown", shown[1].GetProperty("kind").GetString());

        using var txt = await http.GetAsync(shown[0].GetProperty("url").GetString());
        Assert.Equal(HttpStatusCode.OK, txt.StatusCode);
        Assert.Equal("text/plain", txt.Content.Headers.ContentType?.MediaType);
        Assert.Equal("Plain text line 1\nPlain text line 2", await txt.Content.ReadAsStringAsync());
        Assert.False(txt.Headers.Contains("Content-Security-Policy"));

        using var md = await http.GetAsync(shown[1].GetProperty("url").GetString());
        Assert.Equal(HttpStatusCode.OK, md.StatusCode);
        Assert.Equal("text/markdown", md.Content.Headers.ContentType?.MediaType);
        Assert.Contains("# Guide", await md.Content.ReadAsStringAsync());
        Assert.False(md.Headers.Contains("Content-Security-Policy"));
    }

    private static int DoneCount(JsonElement session) => Messages(session).Count(m =>
        m.TryGetProperty("role", out var role) && role.GetString() == "assistant"
        && m.TryGetProperty("text", out var text) && text.GetString() == "Done");

    private static IEnumerable<JsonElement> Messages(JsonElement session) => session.GetProperty("messages").EnumerateArray();

    private static async Task<JsonElement> Post(HttpClient http, string url, object body)
    {
        using var response = await http.PostAsJsonAsync(url, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{url} → {(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<JsonElement> WaitFor(HttpClient http, string sessionId, Func<JsonElement, bool> predicate, int tries = 200)
    {
        JsonElement last = default;
        for (var i = 0; i < tries; i++)
        {
            last = await http.GetFromJsonAsync<JsonElement>($"/api/sessions/{sessionId}");
            if (predicate(last)) return last;
            await Task.Delay(100);
        }
        throw new TimeoutException($"Session never reached the expected state: {last}");
    }
}
