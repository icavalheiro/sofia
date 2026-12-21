using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Sofia.Server.Agent;
using Sofia.Server.Domain;

namespace Sofia.Server.Tests;

/// <summary>Detector logic: no server, no I/O, just the policy.</summary>
public class LoopGuardTests
{
    private static List<ToolCall> Calls(string name, string args) => [new ToolCall { Id = "c1", Name = name, Arguments = args }];

    private static void Steps(LoopGuard guard, int count, string name = "read", string args = """{"path":"a.txt"}""")
    {
        for (var i = 0; i < count; i++) guard.Record(Calls(name, args), progress: false);
    }

    [Fact]
    public void IdenticalStepsTripAtThreshold()
    {
        var guard = new LoopGuard(3, 8);
        Assert.Null(guard.Check(Calls("read", """{"path":"a.txt"}""")));
        Steps(guard, 1);
        Assert.Null(guard.Check(Calls("read", """{"path":"a.txt"}""")));
        Steps(guard, 1);
        var signal = guard.Check(Calls("read", """{"path":"a.txt"}"""));
        Assert.NotNull(signal);
        Assert.Equal(LoopKind.Tools, signal!.Kind);
        Assert.Equal(3, signal.Repeats);
        Assert.Contains("read", signal.Summary);
    }

    [Fact]
    public void DifferentArgumentsAreNotALoop()
    {
        var guard = new LoopGuard(3, 8);
        guard.Record(Calls("read", """{"path":"a.txt"}"""), progress: false);
        guard.Record(Calls("read", """{"path":"b.txt"}"""), progress: false);
        Assert.Null(guard.Check(Calls("read", """{"path":"c.txt"}""")));
    }

    [Fact]
    public void CallOrderDoesNotMatter()
    {
        var guard = new LoopGuard(2, 8);
        guard.Record([new ToolCall { Name = "read", Arguments = """{"path":"a"}""" }, new ToolCall { Name = "read", Arguments = """{"path":"b"}""" }], progress: false);
        Assert.NotNull(guard.Check([new ToolCall { Name = "read", Arguments = """{"path":"b"}""" }, new ToolCall { Name = "read", Arguments = """{"path":"a"}""" }]));
    }

    [Fact]
    public void AChangedFileResetsTheWindow()
    {
        var guard = new LoopGuard(3, 8);
        Steps(guard, 2);
        guard.Record(Calls("write", """{"path":"a.txt"}"""), progress: true);
        Assert.Null(guard.Check(Calls("read", """{"path":"a.txt"}""")));
        Steps(guard, 1);
        Assert.Null(guard.Check(Calls("read", """{"path":"a.txt"}""")));
    }

    [Fact]
    public void AnAcknowledgedLoopAsksAgainAfterAnotherRunOfRepeats()
    {
        var guard = new LoopGuard(3, 8);
        Steps(guard, 2);
        var signal = guard.Check(Calls("read", """{"path":"a.txt"}"""))!;
        Assert.Equal(3, signal.Repeats);
        guard.Acknowledge(signal);
        Steps(guard, 1);                                    // the accepted repetition runs
        Assert.Null(guard.Check(Calls("read", """{"path":"a.txt"}""")));
        Steps(guard, 1);
        Assert.Null(guard.Check(Calls("read", """{"path":"a.txt"}""")));
        Steps(guard, 1);
        var again = guard.Check(Calls("read", """{"path":"a.txt"}"""));
        Assert.NotNull(again);
        Assert.Equal(6, again!.Repeats);
    }

    [Fact]
    public void DisabledGuardNeverFires()
    {
        var guard = new LoopGuard(2, 3, enabled: false);
        Steps(guard, 10);
        Assert.Null(guard.Check(Calls("read", """{"path":"a.txt"}""")));
    }

    [Fact]
    public void RepeatedReasoningLineTripsTheStreamDetector()
    {
        var line = "I should read the file again to be sure.";
        var buffer = string.Concat(Enumerable.Repeat(line + "\n", 8));
        Assert.Equal(line, LoopGuard.RepeatedTail(buffer, 8, out var occurrences));
        Assert.Equal(8, occurrences);
        // Below the threshold nothing happens.
        Assert.Null(LoopGuard.RepeatedTail(string.Concat(Enumerable.Repeat(line + "\n", 7)), 8, out _));
    }

    [Fact]
    public void RepeatedSentenceTripsWithoutLineBreaks()
    {
        var sentence = "I should read the file again to be sure. ";
        var buffer = string.Concat(Enumerable.Repeat(sentence, 10));
        Assert.NotNull(LoopGuard.RepeatedTail(buffer, 8, out _));
    }

    [Fact]
    public void ShortFragmentsAreIgnored()
    {
        var buffer = string.Concat(Enumerable.Repeat("ok\n", 40));
        Assert.Null(LoopGuard.RepeatedTail(buffer, 8, out _));
    }

    [Fact]
    public void NormalProseIsNotALoop()
    {
        var prose = string.Join("\n", Enumerable.Range(1, 30).Select(i => $"Line {i}: the file holds a different value each time."));
        Assert.Null(LoopGuard.RepeatedTail(prose, 8, out _));
    }
}

/// <summary>
/// Scripted OpenAI-compatible endpoint that never makes progress: it answers every step with the same tool call
/// (STEPLOOP) or with one reasoning line repeated forever (THINKLOOP).
/// </summary>
internal sealed class LoopingLlmHandler : HttpMessageHandler
{
    private static int _call;

    /// <summary>Every request body the fake endpoint received, in arrival order.</summary>
    public static readonly System.Collections.Concurrent.ConcurrentQueue<string> Bodies = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri!.ToString();
        if (!url.StartsWith("http://loop.llm/", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);
        if (url.EndsWith("/models", StringComparison.Ordinal))
            return Json("""{"data":[{"id":"fake-model","context_length":16384}]}""");
        var body = await request.Content!.ReadAsStringAsync(ct);
        Bodies.Enqueue(body);

        // A second reasoning pass would otherwise answer the knowledge review with reasoning too; keep it short.
        if (body.Contains("future sessions should know", StringComparison.Ordinal)) return Sse(Text("Nothing to learn."));
        if (body.Contains("THINKLOOP", StringComparison.Ordinal))
        {
            // The same line, streamed one delta at a time: the guard must cut it after the configured repeats.
            var line = """{"choices":[{"index":0,"delta":{"reasoning_content":"I should read the file again.\n"}}]}""";
            var chunks = Enumerable.Repeat(line, 24).Append("""{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""");
            return Sse([.. chunks]);
        }

        var id = $"call_{Interlocked.Increment(ref _call)}";
        return Sse(
            """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"CALLID","function":{"name":"read","arguments":""}}]}}]}""".Replace("CALLID", id),
            """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{\"path\":\"loop.txt\"}"}}]}}]}""",
            """{"choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}""");
    }

    private static string[] Text(string text) =>
    [
        """{"choices":[{"index":0,"delta":{"content":"TEXT"}}]}""".Replace("TEXT", text),
        """{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""",
    ];

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Sse(params string[] chunks)
    {
        var sse = string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n";
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
    }
}

public class LoopGuardRunTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "sofia-loop-" + Guid.NewGuid().ToString("N"));
    private readonly string _project;
    private readonly WebApplicationFactory<Program> _factory;

    public LoopGuardRunTests()
    {
        _project = Path.Combine(_home, "project");
        Directory.CreateDirectory(_project);
        File.WriteAllText(Path.Combine(_project, "loop.txt"), "loop\n");
        // Host configuration instead of the SOFIA_HOME env var: no process-global state, so classes stay parallel.
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Sofia:DataDir", Path.Combine(_home, "data"))
            .ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter, LoopbackStartupFilter>();
                services.AddHttpClient("llm").ConfigurePrimaryHttpMessageHandler(() => new LoopingLlmHandler());
                services.AddHttpClient("probe").ConfigurePrimaryHttpMessageHandler(() => new LoopingLlmHandler());
            }));
    }

    public void Dispose()
    {
        _factory.Dispose();
        try { Directory.Delete(_home, true); } catch { /* the database may still hold the file briefly */ }
    }

    private async Task<(HttpClient Http, string SessionId)> Start(string text)
    {
        var http = _factory.CreateClient();
        var provider = await Post(http, "/api/providers", new { name = "Loop", type = "openai", baseUrl = "http://loop.llm/v1", apiKey = "test" });
        var modelId = $"{provider.GetProperty("id").GetString()}/fake-model";
        var workspace = await Post(http, "/api/workspaces", new { kind = "folder", path = _project });
        var sessionId = workspace.GetProperty("conversations")[0].GetProperty("id").GetString()!;
        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text, modelId, permissionMode = "ask" });
        return (http, sessionId);
    }

    private static JsonElement Card(JsonElement session) =>
        session.GetProperty("messages").EnumerateArray().Last(m => m.TryGetProperty("question", out _));

    private static async Task Answer(HttpClient http, string sessionId, JsonElement card, string answer, string? extra = null)
    {
        var formId = card.GetProperty("question").GetProperty("formId").GetString();
        object body = extra is null
            ? new { answers = new[] { answer } }
            : new { answers = new[] { answer }, extra };
        var reply = await http.PostAsJsonAsync($"/api/sessions/{sessionId}/questions/{formId}", body);
        Assert.True(reply.IsSuccessStatusCode, $"answer -> {(int)reply.StatusCode}");
    }

    private static async Task<string> WaitForBody(string needle, int tries = 150)
    {
        for (var i = 0; i < tries; i++)
        {
            // The first request that carried the note: later steps of the loop repeat the tool call after it.
            var found = LoopingLlmHandler.Bodies.FirstOrDefault(b => b.Contains(needle, StringComparison.Ordinal));
            if (found is not null) return found;
            await Task.Delay(100);
        }
        throw new TimeoutException($"No request body contained: {needle}");
    }

    [Fact]
    public async Task RepeatedStepAsksTheUserAndStopEndsTheTurn()
    {
        var (http, sessionId) = await Start("STEPLOOP check the file");
        var session = await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "question");

        var card = Card(session);
        Assert.Contains("looks like a loop", card.GetProperty("text").GetString());
        Assert.Equal("Continue", card.GetProperty("question").GetProperty("options")[0].GetString());
        Assert.Equal("Stop", card.GetProperty("question").GetProperty("options")[1].GetString());

        await Answer(http, sessionId, card, "Stop");
        session = await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "idle");

        var stopped = session.GetProperty("messages").EnumerateArray()
            .Last(m => m.TryGetProperty("toolCalls", out _));
        Assert.Contains("loop guard", stopped.GetProperty("error").GetString());
        var call = stopped.GetProperty("toolCalls")[0];
        Assert.Equal("error", call.GetProperty("status").GetString());
        Assert.Contains("Skipped", call.GetProperty("error").GetString());
        Assert.Equal("Stop", Card(session).GetProperty("question").GetProperty("resolved").GetString());
    }

    [Fact]
    public async Task ContinueRunsTheStepAndAsksAgainOnlyAfterAnotherRunOfRepeats()
    {
        var (http, sessionId) = await Start("STEPLOOP check the file again");
        var session = await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "question");
        await Answer(http, sessionId, Card(session), "Continue");

        // The accepted repetition executed, and the guard waited for three more identical steps before asking again.
        session = await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "question");
        var calls = session.GetProperty("messages").EnumerateArray()
            .Where(m => m.TryGetProperty("toolCalls", out _))
            .Select(m => m.GetProperty("toolCalls")[0])
            .ToList();
        Assert.Equal(5, calls.Count(c => c.GetProperty("status").GetString() == "success"));

        await Answer(http, sessionId, Card(session), "Stop");
        await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "idle");
    }

    [Fact]
    public async Task RepeatingReasoningIsCutAndTheUserIsAsked()
    {
        var (http, sessionId) = await Start("THINKLOOP decide what to do");
        var session = await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "question");

        var card = Card(session);
        Assert.Contains("repeated the same text", card.GetProperty("text").GetString());
        var cut = session.GetProperty("messages").EnumerateArray().Last(m => m.TryGetProperty("error", out _));
        Assert.Contains("repeating itself", cut.GetProperty("error").GetString());
        // The cut-off reply never reached the tool-call stage: nothing to execute, nothing orphaned in the history.
        Assert.False(cut.TryGetProperty("toolCalls", out _));

        await Answer(http, sessionId, card, "Stop");
        await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "idle");
    }

    [Fact]
    public async Task ContinueWithANoteForwardsItAfterTheToolResults()
    {
        LoopingLlmHandler.Bodies.Clear();
        var (http, sessionId) = await Start("STEPLOOP check the file with a note");
        var session = await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "question");
        await Answer(http, sessionId, Card(session), "Continue", "stop re-reading and explain the cause");

        // The accepted step ran and the note followed its tool result as a user message (never between call and result).
        var body = await WaitForBody("The user added: stop re-reading and explain the cause");
        Assert.True(
            body.IndexOf("The user added: stop re-reading and explain the cause", StringComparison.Ordinal)
                > body.LastIndexOf("\"role\":\"tool\"", StringComparison.Ordinal),
            "the note must come after the step's tool result");

        session = await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "question");
        await Answer(http, sessionId, Card(session), "Stop");
        await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "idle");
    }

    [Fact]
    public async Task ContinueWithANoteForwardsItAfterAStreamCut()
    {
        LoopingLlmHandler.Bodies.Clear();
        var (http, sessionId) = await Start("THINKLOOP decide what to do with a note");
        var session = await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "question");
        await Answer(http, sessionId, Card(session), "Continue", "try another approach");

        var body = await WaitForBody("The user added: try another approach");
        Assert.Contains("The loop guard cut off your previous reply", body);

        session = await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "question");
        await Answer(http, sessionId, Card(session), "Stop");
        await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "idle");
    }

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
