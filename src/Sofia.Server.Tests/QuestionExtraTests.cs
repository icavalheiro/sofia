using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Sofia.Server.Agent;

namespace Sofia.Server.Tests;

/// <summary>
/// Scripted OpenAI-compatible endpoint that asks through the `question` tool (single question for QEXTRA1 /
/// QEXTRA2, a two-question form for QEXTRA3) and answers with plain text once the tool result is in the history.
/// Every request body is kept so a test can assert what the model actually received.
/// </summary>
internal sealed class QuestionLlmHandler : HttpMessageHandler
{
    public static readonly System.Collections.Concurrent.ConcurrentQueue<string> Bodies = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri!.ToString();
        if (!url.StartsWith("http://question.llm/", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);
        if (url.EndsWith("/models", StringComparison.Ordinal))
            return Json("""{"data":[{"id":"fake-model","context_length":16384}]}""");
        var body = await request.Content!.ReadAsStringAsync(ct);
        Bodies.Enqueue(body);

        if (body.Contains("future sessions should know", StringComparison.Ordinal)) return Sse(Text("Nothing to learn."));
        if (body.Contains("\"role\":\"tool\"", StringComparison.Ordinal)) return Sse(Text("Done"));
        if (body.Contains("QEXTRA3", StringComparison.Ordinal))
            return Sse(ToolCall("call_q3", """{"questions":[{"question":"Which database?","options":["SQLite","Postgres"]},{"question":"Which UI?","options":["Vue","Avalonia"]}]}"""));
        return Sse(ToolCall("call_q1", """{"questions":[{"question":"Which approach?","options":["Option A","Option B"]}]}"""));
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
            ["function"] = new Dictionary<string, object?> { ["name"] = "question", ["arguments"] = "" },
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

public class QuestionExtraTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "sofia-question-" + Guid.NewGuid().ToString("N"));
    private readonly string _project;
    private readonly WebApplicationFactory<Program> _factory;

    public QuestionExtraTests()
    {
        _project = Path.Combine(_home, "project");
        Directory.CreateDirectory(_project);
        // Host configuration instead of the SOFIA_HOME env var: no process-global state, so classes stay parallel.
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Sofia:DataDir", Path.Combine(_home, "data"))
            .ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter, LoopbackStartupFilter>();
                services.AddHttpClient("llm").ConfigurePrimaryHttpMessageHandler(() => new QuestionLlmHandler());
                services.AddHttpClient("probe").ConfigurePrimaryHttpMessageHandler(() => new QuestionLlmHandler());
            }));
    }

    public void Dispose()
    {
        _factory.Dispose();
        try { Directory.Delete(_home, true); } catch { /* the database may still hold the file briefly */ }
    }

    [Fact]
    public async Task NoteAddedToASingleQuestionReachesTheModelAndTheCard()
    {
        QuestionLlmHandler.Bodies.Clear();
        var (http, sessionId) = await Start("QEXTRA1 pick one");
        var session = await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "question");
        var card = Card(session, "question");
        Assert.Equal("Which approach?", card.GetProperty("question").GetProperty("prompt").GetString());
        var formId = card.GetProperty("question").GetProperty("formId").GetString();

        var reply = await http.PostAsJsonAsync($"/api/sessions/{sessionId}/questions/{formId}",
            new { answers = new[] { "Option A" }, extra = "  also keep the README updated  " });
        Assert.True(reply.IsSuccessStatusCode, $"answer -> {(int)reply.StatusCode}");

        session = await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "idle");
        var answered = Card(session, "question").GetProperty("question");
        Assert.Equal("Option A", answered.GetProperty("resolved").GetString());
        Assert.Equal("also keep the README updated", answered.GetProperty("extra").GetString());

        var next = QuestionLlmHandler.Bodies.First(b => b.Contains("\"role\":\"tool\"", StringComparison.Ordinal));
        Assert.Contains("Q: Which approach?", next);
        Assert.Contains("A: Option A", next);
        Assert.Contains("Additional note from the user: also keep the README updated", next);
    }

    [Fact]
    public async Task AnsweringWithoutANoteWorksAsBefore()
    {
        QuestionLlmHandler.Bodies.Clear();
        var (http, sessionId) = await Start("QEXTRA2 pick one");
        var session = await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "question");
        var formId = Card(session, "question").GetProperty("question").GetProperty("formId").GetString();

        // The pre-existing body shape (no extra) must keep working: old clients and ACP post it.
        var reply = await http.PostAsJsonAsync($"/api/sessions/{sessionId}/questions/{formId}", new { answers = new[] { "Option B" } });
        Assert.True(reply.IsSuccessStatusCode, $"answer -> {(int)reply.StatusCode}");

        session = await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "idle");
        var answered = Card(session, "question").GetProperty("question");
        Assert.Equal("Option B", answered.GetProperty("resolved").GetString());
        Assert.True(!answered.TryGetProperty("extra", out var extra) || extra.ValueKind == JsonValueKind.Null);

        var next = QuestionLlmHandler.Bodies.First(b => b.Contains("\"role\":\"tool\"", StringComparison.Ordinal));
        Assert.Contains("A: Option B", next);
        Assert.DoesNotContain("Additional note from the user", next);
    }

    [Fact]
    public async Task NoteAddedToAMultiQuestionFormReachesTheModelAndTheCard()
    {
        QuestionLlmHandler.Bodies.Clear();
        var (http, sessionId) = await Start("QEXTRA3 pick two");
        var session = await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "question");
        var set = Card(session, "questionSet").GetProperty("questionSet");
        Assert.Equal(2, set.GetProperty("questions").GetArrayLength());
        var formId = set.GetProperty("formId").GetString();

        var reply = await http.PostAsJsonAsync($"/api/sessions/{sessionId}/questions/{formId}",
            new { answers = new object?[] { "SQLite", new[] { "Vue" } }, extra = "keep it local-first" });
        Assert.True(reply.IsSuccessStatusCode, $"answer -> {(int)reply.StatusCode}");

        session = await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "idle");
        var answered = Card(session, "questionSet").GetProperty("questionSet");
        Assert.Equal("keep it local-first", answered.GetProperty("extra").GetString());

        var next = QuestionLlmHandler.Bodies.First(b => b.Contains("\"role\":\"tool\"", StringComparison.Ordinal));
        Assert.Contains("A: SQLite", next);
        Assert.Contains("A: Vue", next);
        Assert.Contains("Additional note from the user: keep it local-first", next);
    }

    private async Task<(HttpClient Http, string SessionId)> Start(string text)
    {
        var http = _factory.CreateClient();
        var provider = await Post(http, "/api/providers", new { name = "Question", type = "openai", baseUrl = "http://question.llm/v1", apiKey = "test" });
        var modelId = $"{provider.GetProperty("id").GetString()}/fake-model";
        var workspace = await Post(http, "/api/workspaces", new { kind = "folder", path = _project });
        var sessionId = workspace.GetProperty("conversations")[0].GetProperty("id").GetString()!;
        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text, modelId, permissionMode = "ask" });
        return (http, sessionId);
    }

    private static JsonElement Card(JsonElement session, string property) =>
        session.GetProperty("messages").EnumerateArray().Last(m => m.TryGetProperty(property, out _));

    private static async Task<JsonElement> Post(HttpClient http, string url, object body)
    {
        var response = await http.PostAsJsonAsync(url, body);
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
}
