using System.Collections.Concurrent;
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
using Sofia.Server.Infrastructure;

namespace Sofia.Server.Tests;

/// <summary>
/// OpenAI-compatible endpoint that answers the chat-title naming call (recognised by its system prompt) with
/// <see cref="Answer"/> and everything else with a plain reply, so an agent run completes in one step.
/// </summary>
internal sealed class ChatTitleHandler : HttpMessageHandler
{
    /// <summary>Every chat-completion body received (handlers are created per named client).</summary>
    public static readonly ConcurrentBag<string> Bodies = [];

    /// <summary>Number of naming calls seen so far.</summary>
    public static int NamingCalls;

    /// <summary>Chat-completion requests in arrival order: "chat" for a run step, "naming" for the title call.</summary>
    public static readonly ConcurrentQueue<string> Order = new();

    /// <summary>What the naming call answers; '' answers an empty stream (a model that says nothing).</summary>
    public static volatile string Answer = "Rename chat with the model";

    /// <summary>When true the naming call fails with HTTP 500.</summary>
    public static volatile bool Fail;

    /// <summary>When set, the naming call waits for this gate before answering (proves the in-flight state).</summary>
    public static volatile TaskCompletionSource? Gate;

    /// <summary>When true the run's chat step asks to write hello.txt, so the run pauses on the permission card.</summary>
    public static volatile bool AskPermission;

    public const string Marker = "specialist in naming chat windows";

    public static void Reset()
    {
        Bodies.Clear();
        Order.Clear();
        NamingCalls = 0;
        Answer = "Rename chat with the model";
        Fail = false;
        Gate = null;
        AskPermission = false;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri!.ToString();
        if (url.EndsWith("/models", StringComparison.Ordinal))
            return Json("""{"data":[{"id":"titler","context_length":16384}]}""");
        // Anything else (local runtime model probes such as `/props` or `/api/show`) is not a chat call.
        if (!url.EndsWith("/chat/completions", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);

        var body = await request.Content!.ReadAsStringAsync(ct);
        Bodies.Add(body);
        if (body.Contains(Marker, StringComparison.Ordinal))
        {
            Order.Enqueue("naming");
            Interlocked.Increment(ref NamingCalls);
            if (Gate is { } gate) await gate.Task.WaitAsync(ct);
            if (Fail)
                return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("""{"error":{"message":"boom"}}""", Encoding.UTF8, "application/json"),
                };
            return Sse(Delta(Answer));
        }
        Order.Enqueue("chat");
        if (AskPermission && !body.Contains("\"role\":\"tool\"", StringComparison.Ordinal)) return Sse(WriteScript());
        return Sse(Delta("Done."));
    }

    /// <summary>A write tool call for hello.txt, which pauses the run on the permission card.</summary>
    private static string[] WriteScript() =>
    [
        """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_1","function":{"name":"write","arguments":"{\"path\":\"hello.txt\",\"content\":\"hi\\n\"}"}}]}}]}""",
        """{"choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}""",
    ];

    private static string[] Delta(string text) =>
    [
        "{\"choices\":[{\"index\":0,\"delta\":{\"content\":" + JsonSerializer.Serialize(text) + "}}]}",
        """{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""",
    ];

    private static HttpResponseMessage Sse(string[] chunks) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n", Encoding.UTF8, "text/event-stream"),
        };

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

public sealed class ChatTitleTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "sofia-title-" + Guid.NewGuid().ToString("N"));
    private readonly string _project;
    private readonly WebApplicationFactory<Program> _factory;

    public ChatTitleTests()
    {
        _project = Path.Combine(_home, "project");
        Directory.CreateDirectory(_project);
        ChatTitleHandler.Reset();
        // Data dir through host configuration, not the SOFIA_HOME env var: xUnit runs classes in parallel and the
        // env var is process-wide, so setting it would make another test class open the wrong database.
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Sofia:DataDir", Path.Combine(_home, "data"))
            .ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter, LoopbackStartupFilter>();
                services.AddHttpClient("llm").ConfigurePrimaryHttpMessageHandler(() => new ChatTitleHandler());
                services.AddHttpClient("probe").ConfigurePrimaryHttpMessageHandler(() => new ChatTitleHandler());
            }));
        // The knowledge review that follows a finished run calls the same model: switch it off so the request log holds
        // only the naming calls and the conversations' own requests (the handler's log is shared across tests).
        using var http = _factory.CreateClient();
        http.PatchAsJsonAsync("/api/config", new { knowledge = false }).GetAwaiter().GetResult().EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task FirstPromptNamesTheChatWithOneTinyModelCall()
    {
        var http = _factory.CreateClient();
        var (sessionId, modelId) = await NewChatAsync(http);
        const string prompt = "Refactor the sidebar component so rows show status badges";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ChatTitleHandler.Gate = gate;

        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text = prompt, modelId });
        await WaitUntilAsync(() => ChatTitleHandler.NamingCalls > 0);

        // The reply waits behind the naming call: only the naming request has reached the model, the user message is
        // already in the transcript and the chat keeps its default title (no first-line placeholder).
        Assert.Equal(["naming"], ChatTitleHandler.Order.ToList());
        var session = await http.GetFromJsonAsync<JsonElement>($"/api/sessions/{sessionId}");
        Assert.Equal(Session.Defaults.Title, session.GetProperty("title").GetString());
        Assert.Equal("working", session.GetProperty("status").GetString());
        var transcript = session.GetProperty("messages").EnumerateArray().ToList();
        Assert.Single(transcript);
        Assert.Equal("user", transcript[0].GetProperty("role").GetString());

        gate.SetResult();
        // The title lands first, then the run continues and answers (the test waits for the end so nothing of this
        // run leaks into the next test's request log).
        await WaitFor(http, sessionId, s => s.GetProperty("title").GetString() == "Rename chat with the model"
            && s.GetProperty("status").GetString() == "idle");

        // Exactly one naming call: the static rules in the system message, the user's prompt as the user message.
        var naming = ChatTitleHandler.Bodies.Where(b => b.Contains(ChatTitleHandler.Marker, StringComparison.Ordinal)).ToList();
        Assert.Single(naming);
        var body = naming[0];
        Assert.Contains(prompt, body);
        Assert.DoesNotContain("\"tools\"", body, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal("titler", root.GetProperty("model").GetString());
        var maxTokens = root.TryGetProperty("max_tokens", out var t) ? t.GetInt32() : root.GetProperty("max_completion_tokens").GetInt32();
        Assert.InRange(maxTokens, 1, 256);
        var messages = root.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(2, messages.Count);
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        // The system message is the constant instruction (no user text, so providers can cache it) ...
        Assert.Equal(ChatTitleService.SystemPrompt, messages[0].GetProperty("content").GetString());
        Assert.DoesNotContain(prompt, messages[0].GetProperty("content").GetString()!);
        // ... and the prompt to name arrives as the user turn, capped so a pasted file cannot bloat the call.
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal(prompt, messages[1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task LongFirstPromptsAreCappedInTheNamingCall()
    {
        var http = _factory.CreateClient();
        var (sessionId, modelId) = await NewChatAsync(http);
        var prompt = "PREFIXSTART " + new string('x', ChatTitleService.MaxPromptChars * 2);

        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text = prompt, modelId });
        await WaitFor(http, sessionId, s => s.GetProperty("title").GetString() == "Rename chat with the model"
            && s.GetProperty("status").GetString() == "idle");

        var naming = ChatTitleHandler.Bodies.Single(b => b.Contains(ChatTitleHandler.Marker, StringComparison.Ordinal));
        using var doc = JsonDocument.Parse(naming);
        var sent = doc.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!;
        Assert.Equal(ChatTitleService.MaxPromptChars, sent.Length);
        Assert.StartsWith("PREFIXSTART", sent);
    }

    /// <summary>
    /// A first message that is a slash command carries almost no topic ("/update"): the naming call reads the command's
    /// expanded instructions instead, so the chat gets a meaningful title.
    /// </summary>
    [Fact]
    public async Task SlashCommandsAreNamedFromTheirExpandedInstructions()
    {
        var http = _factory.CreateClient();
        var (sessionId, modelId) = await NewChatAsync(http);
        var directory = Path.Combine(_project, ".sofia", "commands");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "update.md"), "Update every dependency to its newest compatible version and rerun the tests.");
        (await http.PatchAsJsonAsync($"/api/sessions/{sessionId}", new { modelId })).EnsureSuccessStatusCode();

        await Post(http, $"/api/sessions/{sessionId}/command", new { name = "update" });

        await WaitFor(http, sessionId, s => s.GetProperty("title").GetString() == "Rename chat with the model"
            && s.GetProperty("status").GetString() == "idle");
        var naming = ChatTitleHandler.Bodies.Single(b => b.Contains(ChatTitleHandler.Marker, StringComparison.Ordinal));
        using var doc = JsonDocument.Parse(naming);
        var sent = doc.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!;
        Assert.Contains("Update every dependency", sent);
        Assert.DoesNotContain("/update", sent);
    }

    [Fact]
    public async Task ASecondPromptDoesNotNameTheChatAgain()
    {
        var http = _factory.CreateClient();
        var (sessionId, modelId) = await NewChatAsync(http);

        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text = "first question about the build", modelId });
        await WaitFor(http, sessionId, s => s.GetProperty("title").GetString() == "Rename chat with the model"
            && s.GetProperty("status").GetString() == "idle");

        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text = "second question", modelId });
        await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "idle"
            && s.GetProperty("messages").EnumerateArray().Count(m => m.GetProperty("role").GetString() == "user") >= 2);

        Assert.Equal(1, ChatTitleHandler.NamingCalls);
        var session = await http.GetFromJsonAsync<JsonElement>($"/api/sessions/{sessionId}");
        Assert.Equal("Rename chat with the model", session.GetProperty("title").GetString());
    }

    /// <summary>
    /// A local runtime is single client: the naming call runs before the reply's first request, so the title is served
    /// while the run waits for it instead of after the whole reply.
    /// </summary>
    [Fact]
    public async Task SingleClientModelIsNamedBeforeItsFirstRequest()
    {
        var http = _factory.CreateClient();
        var provider = await Post(http, "/api/providers", new { name = "LocalFake", type = "openai", baseUrl = "http://127.0.0.1:9/v1", apiKey = "test" });
        var modelId = $"{provider.GetProperty("id").GetString()}/titler";
        var workspace = await Post(http, "/api/workspaces", new { kind = "folder", path = _project });
        var sessionId = workspace.GetProperty("conversations")[0].GetProperty("id").GetString()!;

        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text = "make the title come first", modelId });

        await WaitFor(http, sessionId, s => s.GetProperty("title").GetString() == "Rename chat with the model"
            && s.GetProperty("status").GetString() == "idle");
        Assert.Equal(["naming", "chat"], ChatTitleHandler.Order.ToList());
    }

    /// <summary>A naming call that never answers must not hold the reply: the prompt's first line names the chat then.</summary>
    [Fact]
    public async Task AStuckNamingCallDoesNotHoldTheReply()
    {
        var http = _factory.CreateClient();
        var (sessionId, modelId) = await NewChatAsync(http);
        _factory.Services.GetRequiredService<ChatTitleService>().Wait = TimeSpan.FromMilliseconds(300);
        ChatTitleHandler.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text = "Name this after a timeout\nwith more detail below", modelId });

        await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "idle"
            && s.GetProperty("title").GetString() == "Name this after a timeout");
        var session = await http.GetFromJsonAsync<JsonElement>($"/api/sessions/{sessionId}");
        Assert.Contains(session.GetProperty("messages").EnumerateArray(), m => m.GetProperty("text").GetString() == "Done.");
    }

    /// <summary>A subagent conversation is named from the task text without asking the model.</summary>
    [Fact]
    public async Task SubagentChildrenKeepTheFirstLineTitleWithoutCallingTheModel()
    {
        var http = _factory.CreateClient();
        var (sessionId, modelId) = await NewChatAsync(http);
        var db = _factory.Services.GetRequiredService<Sofia.Server.Data.SofiaDb>();
        var store = _factory.Services.GetRequiredService<SessionStore>();
        var parent = db.Sessions.FindById(sessionId)!;
        var workspace = db.Workspaces.FindById(parent.WorkspaceId)!;
        var child = store.CreateSession(workspace, null, template: parent, parentId: parent.Id, agent: "general");
        child.ModelId = modelId;
        store.SaveSession(child);

        store.AddMessage(child, new Message { Role = "user", Text = "report the build status\nwith details" });

        await WaitFor(http, child.Id, s => s.GetProperty("title").GetString() == "report the build status");
        Assert.Equal(0, ChatTitleHandler.NamingCalls);
    }

    /// <summary>
    /// A run that pauses on a permission card still has a named chat: the naming call already ran before the reply
    /// started, so the conversation never sits on "New conversation" while the user decides.
    /// </summary>
    [Fact]
    public async Task SingleClientModelNamesTheChatBeforeItsRunPausesForPermission()
    {
        var http = _factory.CreateClient();
        var provider = await Post(http, "/api/providers", new { name = "LocalFake", type = "openai", baseUrl = "http://127.0.0.1:9/v1", apiKey = "test" });
        var modelId = $"{provider.GetProperty("id").GetString()}/titler";
        var workspace = await Post(http, "/api/workspaces", new { kind = "folder", path = _project });
        var sessionId = workspace.GetProperty("conversations")[0].GetProperty("id").GetString()!;
        ChatTitleHandler.AskPermission = true;

        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text = "write hello.txt please", modelId, permissionMode = "ask" });

        await WaitFor(http, sessionId, s => s.GetProperty("title").GetString() == "Rename chat with the model"
            && s.GetProperty("status").GetString() == "permission");
        Assert.False(File.Exists(Path.Combine(_project, "hello.txt")));
        // Leave the run finished rather than paused, so nothing of it is still around when the next test starts.
        (await http.PostAsync($"/api/sessions/{sessionId}/abort", null)).EnsureSuccessStatusCode();
        await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "idle");
    }

    [Fact]
    public async Task ModelFailureFallsBackToTheFirstLineOfThePrompt()
    {
        var http = _factory.CreateClient();
        var (sessionId, modelId) = await NewChatAsync(http);
        ChatTitleHandler.Fail = true;

        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text = "Fix the broken login redirect\nwith more detail below", modelId });

        await WaitFor(http, sessionId, s => s.GetProperty("title").GetString() == "Fix the broken login redirect"
            && s.GetProperty("status").GetString() == "idle");
        Assert.Equal(1, ChatTitleHandler.NamingCalls);
    }

    [Fact]
    public async Task AnEmptyAnswerFallsBackToTheFirstLineOfThePrompt()
    {
        var http = _factory.CreateClient();
        var (sessionId, modelId) = await NewChatAsync(http);
        ChatTitleHandler.Answer = "";

        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text = "Explain the event dispatcher\nand how handlers run", modelId });

        await WaitFor(http, sessionId, s => s.GetProperty("title").GetString() == "Explain the event dispatcher"
            && s.GetProperty("status").GetString() == "idle");
    }

    [Fact]
    public async Task AManualRenameWhileTheCallIsInFlightIsNeverOverwritten()
    {
        var http = _factory.CreateClient();
        var (sessionId, modelId) = await NewChatAsync(http);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ChatTitleHandler.Gate = gate;

        await Post(http, $"/api/sessions/{sessionId}/prompt", new { text = "something that asks for a model name", modelId });
        await WaitUntilAsync(() => ChatTitleHandler.NamingCalls > 0);

        // While the naming call hangs, the user names the chat themselves.
        var patched = await http.PatchAsJsonAsync($"/api/sessions/{sessionId}", new { title = "My own name" });
        patched.EnsureSuccessStatusCode();
        gate.SetResult();

        await WaitFor(http, sessionId, s => s.GetProperty("status").GetString() == "idle");
        await Task.Delay(500);
        var session = await http.GetFromJsonAsync<JsonElement>($"/api/sessions/{sessionId}");
        Assert.Equal("My own name", session.GetProperty("title").GetString());
    }

    [Theory]
    [InlineData("Fix login bug", "Fix login bug")]
    [InlineData("\"Fix login bug\"", "Fix login bug")]
    [InlineData("Title: Fix login bug\nSecond line ignored", "Fix login bug")]
    [InlineData("## **Fix login bug**", "Fix login bug")]
    [InlineData("`Fix login bug`", "Fix login bug")]
    [InlineData("\n\n  \n", null)]
    public void CleanKeepsOneShortTitleLine(string answer, string? expected) =>
        Assert.Equal(expected, ChatTitleService.Clean(answer));

    [Fact]
    public void CleanCapsLongAnswersOnAWordBoundary()
    {
        var cleaned = ChatTitleService.Clean("This is a very long conversation title that goes far beyond the sixty character limit")!;
        Assert.True(cleaned.Length <= ChatTitleService.MaxTitleChars, $"{cleaned.Length} chars: {cleaned}");
        Assert.StartsWith("This is a very long conversation title that goes far", cleaned);
        Assert.DoesNotContain("  ", cleaned);
    }

    /// <summary>A workspace with one fresh conversation and the fake provider configured.</summary>
    private async Task<(string SessionId, string ModelId)> NewChatAsync(HttpClient http)
    {
        var provider = await Post(http, "/api/providers", new { name = "TitleFake", type = "openai", baseUrl = "http://title.llm/v1", apiKey = "test" });
        var modelId = $"{provider.GetProperty("id").GetString()}/titler";
        var workspace = await Post(http, "/api/workspaces", new { kind = "folder", path = _project });
        var sessionId = workspace.GetProperty("conversations")[0].GetProperty("id").GetString()!;
        return (sessionId, modelId);
    }

    private static async Task<JsonElement> Post(HttpClient http, string url, object body)
    {
        var response = await http.PostAsJsonAsync(url, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{url} → {(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    // Generous timeouts: the full suite runs every test class' server in parallel, so a request can take a while.
    private static async Task WaitUntilAsync(Func<bool> condition, int tries = 300)
    {
        for (var i = 0; i < tries; i++)
        {
            if (condition()) return;
            await Task.Delay(100);
        }
        throw new TimeoutException("Condition was never reached.");
    }

    private static async Task WaitFor(HttpClient http, string sessionId, Func<JsonElement, bool> predicate, int tries = 300)
    {
        JsonElement last = default;
        for (var i = 0; i < tries; i++)
        {
            last = await http.GetFromJsonAsync<JsonElement>($"/api/sessions/{sessionId}");
            if (predicate(last)) return;
            await Task.Delay(100);
        }
        throw new TimeoutException($"Session never reached the expected state: {last}");
    }

    public void Dispose()
    {
        _factory.Dispose();
        try { Directory.Delete(_home, true); } catch { /* the database may still hold the file briefly */ }
    }
}
