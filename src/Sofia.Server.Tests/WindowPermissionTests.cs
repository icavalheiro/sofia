using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Sofia.Server.Data;
using Sofia.Server.Domain;
using Sofia.Server.Infrastructure;

namespace Sofia.Server.Tests;

/// <summary>
/// The per-window permission gate: a capture asks in every mode, a "for this window" grant is stored in the session,
/// and neither a tool-level grant nor a global permission mode bypasses it.
/// </summary>
public class WindowPermissionTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "sofia-window-perm-" + Guid.NewGuid().ToString("N"));
    private readonly FakeCapture _capture = new();
    private readonly WebApplicationFactory<Program> _factory;

    public WindowPermissionTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Sofia:DataDir", Path.Combine(_home, "data"))
            .ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter, LoopbackStartupFilter>();
                services.AddHttpClient("llm").ConfigurePrimaryHttpMessageHandler(() => new ScreenLlmHandler());
                services.AddHttpClient("probe").ConfigurePrimaryHttpMessageHandler(() => new ScreenLlmHandler());
                services.AddSingleton<IWindowCapture>(_capture);
            }));
    }

    private sealed class FakeCapture : IWindowCapture
    {
        public bool IsSupported => true;
        public int Captures;
        public IReadOnlyList<NativeWindowInfo> List() =>
        [
            new("101", "Notepad", 111, "notepad", "notepad.exe", 0, 0, 640, 480, false),
            new("202", "Calculator", 222, "calculator", "calc.exe", 0, 0, 400, 300, false),
        ];
        public byte[] Capture(NativeWindowInfo window)
        {
            Interlocked.Increment(ref Captures);
            return PngEncoder.EncodeBgra(2, 2, new byte[16]);
        }
    }

    /// <summary>Scripted OpenAI-compatible endpoint: one screen call per prompt, then a plain answer.</summary>
    private sealed class ScreenLlmHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            if (url.EndsWith("/models", StringComparison.Ordinal))
                return Json("""{"data":[{"id":"fake-model","context_length":16384}]}""");

            var body = await request.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var messages = doc.RootElement.GetProperty("messages");
            var last = messages[messages.GetArrayLength() - 1];
            if (last.GetProperty("role").GetString() == "tool") return Sse(Answer);

            // Only the newest user message picks the script: earlier turns keep their markers in the history.
            // A screenshot is sent back as a user turn with an array of content parts — answer it, do not parse it.
            var content = last.GetProperty("content");
            if (content.ValueKind != JsonValueKind.String) return Sse(Answer);
            var text = content.GetString() ?? "";
            return Sse(text.Contains("SCREENW2", StringComparison.Ordinal) ? Capture2Script
                : text.Contains("SCREENLIST", StringComparison.Ordinal) ? ListScript
                : Capture1Script);
        }
    }

    [Fact]
    public async Task FullModeAsksPerWindowAndRemembersOnlyThatWindow()
    {
        var (http, sessionId, modelId) = await NewSession();

        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text = "SCREENW1 capture", modelId, permissionMode = "full" });
        var session = await WaitFor(http, sessionId, s => Status(s) == "permission");
        var card = Card(session);
        Assert.Equal("screen", CardString(card, "tool"));
        Assert.Contains("Capture window: Notepad", CardString(card, "description"));
        Assert.Equal(["Allow once", "Always allow this window", "Deny"], Choices(card));
        await Reply(http, sessionId, card, "always");
        session = await RunToIdle(http, sessionId);
        Assert.Equal(1, _capture.Captures);
        Assert.Contains("win:101:111", StoredAllowedWindows(sessionId));

        // The same window is already approved, in the same session.
        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text = "SCREENW1 again", modelId, permissionMode = "full" });
        session = await RunToIdle(http, sessionId, expectedDone: 2);
        Assert.Single(Cards(session));
        Assert.Equal(2, _capture.Captures);

        // A different window still asks, and "Allow once" does not persist.
        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text = "SCREENW2 capture", modelId, permissionMode = "full" });
        session = await WaitFor(http, sessionId, s => Status(s) == "permission");
        Assert.Contains("Calculator", CardString(Card(session), "description"));
        await Reply(http, sessionId, Card(session), "once");
        session = await RunToIdle(http, sessionId, expectedDone: 3);
        Assert.DoesNotContain("win:202:222", StoredAllowedWindows(sessionId));

        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text = "SCREENW2 again", modelId, permissionMode = "full" });
        await WaitFor(http, sessionId, s => Status(s) == "permission");
    }

    [Fact]
    public async Task DenyBlocksTheCapture()
    {
        var (http, sessionId, modelId) = await NewSession();
        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text = "SCREENW1 capture", modelId, permissionMode = "full" });

        var session = await WaitFor(http, sessionId, s => Status(s) == "permission");
        await Reply(http, sessionId, Card(session), "reject");
        session = await RunToIdle(http, sessionId);

        Assert.Equal(0, _capture.Captures);
        Assert.Contains("denied permission to capture that window", ToolText(session));
        Assert.Empty(StoredAllowedWindows(sessionId));
    }

    [Fact]
    public async Task ToolLevelGrantDoesNotBypassWindowApproval()
    {
        var (http, sessionId, modelId) = await NewSession();

        // Approving the plain `list` card grants the tool for the session, not its windows.
        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text = "SCREENLIST windows", modelId, permissionMode = "ask" });
        var session = await WaitFor(http, sessionId, s => Status(s) == "permission");
        Assert.Contains("List native OS windows", CardString(Card(session), "description"));
        Assert.Equal(["Allow once", "Allow for this session", "Deny"], Choices(Card(session)));
        await Reply(http, sessionId, Card(session), "always");
        await RunToIdle(http, sessionId);
        Assert.Contains("screen", StoredAllowedTools(sessionId));

        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text = "SCREENW1 capture", modelId, permissionMode = "full" });
        await WaitFor(http, sessionId, s => Status(s) == "permission");
        Assert.Equal(0, _capture.Captures);
    }

    [Fact]
    public async Task ANewSessionAsksAgain()
    {
        var (http, sessionId, modelId) = await NewSession();
        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text = "SCREENW1 capture", modelId, permissionMode = "full" });
        var session = await WaitFor(http, sessionId, s => Status(s) == "permission");
        await Reply(http, sessionId, Card(session), "always");
        await RunToIdle(http, sessionId);

        var other = await Post(http, "/api/workspaces", new { kind = "chat" });
        var sessionId2 = other.GetProperty("conversations")[0].GetProperty("id").GetString()!;
        await Post(http, $"/api/sessions/{sessionId2}/prompt", new { text = "SCREENW1 capture", modelId, permissionMode = "full" });
        await WaitFor(http, sessionId2, s => Status(s) == "permission");
        Assert.Equal(1, _capture.Captures);
    }

    // --- helpers ---------------------------------------------------------------

    private async Task<(HttpClient Http, string SessionId, string ModelId)> NewSession()
    {
        var http = _factory.CreateClient();
        var provider = await Post(http, "/api/providers", new { name = "Fake", type = "openai", baseUrl = "http://fake.llm/v1", apiKey = "test" });
        var modelId = $"{provider.GetProperty("id").GetString()}/fake-model";
        var workspace = await Post(http, "/api/workspaces", new { kind = "chat" });
        var sessionId = workspace.GetProperty("conversations")[0].GetProperty("id").GetString()!;
        return (http, sessionId, modelId);
    }

    private List<string> StoredAllowedWindows(string sessionId) => StoredSession(sessionId).AllowedWindows;
    private List<string> StoredAllowedTools(string sessionId) => StoredSession(sessionId).AllowedTools;

    private Session StoredSession(string sessionId)
    {
        using var db = new SofiaDb(Path.Combine(_home, "data", "sofia.sqlite"));
        return db.Sessions.FindById(sessionId) ?? throw new InvalidOperationException("Session is missing from the store.");
    }

    private static string Status(JsonElement session) => session.GetProperty("status").GetString() ?? "";
    private static string ToolText(JsonElement session) => string.Concat(Messages(session)
        .Where(m => m.TryGetProperty("toolCalls", out _))
        .SelectMany(m => m.GetProperty("toolCalls").EnumerateArray())
        .SelectMany(t => new[] { "output", "error" }.Select(k => t.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "")));

    private static IEnumerable<JsonElement> Messages(JsonElement session) => session.GetProperty("messages").EnumerateArray();
    private static List<JsonElement> Cards(JsonElement session) => Messages(session)
        .Where(m => m.TryGetProperty("permission", out _)).Select(m => m.GetProperty("permission")).ToList();

    private static JsonElement Card(JsonElement session) => Cards(session)
        .Last(p => !p.TryGetProperty("resolved", out var resolved) || resolved.ValueKind == JsonValueKind.Null);

    private static string CardString(JsonElement card, string name) => card.GetProperty(name).GetString() ?? "";
    private static string[] Choices(JsonElement card) => card.GetProperty("choices").EnumerateArray().Select(c => c.GetString() ?? "").ToArray();

    private static async Task Reply(HttpClient http, string sessionId, JsonElement card, string decision)
    {
        using var response = await http.PostAsJsonAsync($"/api/sessions/{sessionId}/permissions/{CardString(card, "requestId")}", new { decision });
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
    }

    /// <summary>
    /// Waits for the assistant's final answer of a turn. Counting "Done" answers avoids a race where the session is
    /// still idle right after the prompt POST and the previous turn's answer is mistaken for this one's.
    /// </summary>
    private static async Task<JsonElement> RunToIdle(HttpClient http, string sessionId, int expectedDone = 1)
    {
        return await WaitFor(http, sessionId, s => Status(s) == "idle" && CountDone(s) >= expectedDone);
    }

    private static int CountDone(JsonElement session) => Messages(session).Count(m =>
        m.TryGetProperty("role", out var role) && role.GetString() == "assistant"
        && m.TryGetProperty("text", out var text) && text.GetString() == "Done");

    private static async Task<JsonElement> Post(HttpClient http, string url, object body)
    {
        using var response = await http.PostAsJsonAsync(url, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{url} → {(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<JsonElement> WaitFor(HttpClient http, string sessionId, Func<JsonElement, bool> predicate, int tries = 150)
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

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Sse(params string[] chunks) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n", Encoding.UTF8, "text/event-stream"),
    };

    private static readonly string[] Answer =
    [
        """{"choices":[{"index":0,"delta":{"content":"Done"}}]}""",
        """{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""",
    ];

    private static readonly string[] Capture1Script = ScreenScript("""{\"action\":\"capture\",\"id\":\"101\",\"pid\":111,\"title\":\"Notepad\"}""");
    private static readonly string[] Capture2Script = ScreenScript("""{\"action\":\"capture\",\"id\":\"202\",\"pid\":222,\"title\":\"Calculator\"}""");
    private static readonly string[] ListScript = ScreenScript("""{\"action\":\"list\"}""");

    private static string[] ScreenScript(string escapedArguments) =>
    [
        """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_s1","function":{"name":"screen","arguments":""}}]}}]}""",
        "{\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"" + escapedArguments + "\"}}]}}]}",
        """{"choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}""",
    ];

    public void Dispose()
    {
        _factory.Dispose();
        try { Directory.Delete(_home, true); } catch { /* SQLite may hold the file briefly */ }
    }
}
