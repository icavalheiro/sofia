#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0

// Fake OpenAI-compatible endpoint that asks the user through the `question` tool (one question by default, a
// two-question form when the prompt contains TWOQ) and answers with plain text once the tool result arrives.
// Every request body is appended to question-provider.log so the UI check can confirm the note reached the model.
// Payloads are built as raw strings (no reflection-based JSON) so the file-based app runs with the .NET 10
// file-based defaults. Used only for manual UI verification.

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
var logPath = Path.Combine(Directory.GetCurrentDirectory(), "question-provider.log");
const string models = """{"object":"list","data":[{"id":"question-model","object":"model","context_length":32768}]}""";

app.MapGet("/v1/models", () => Results.Content(models, "application/json"));

app.MapPost("/v1/chat/completions", async (HttpContext ctx) =>
{
    using var reader = new StreamReader(ctx.Request.Body);
    var body = await reader.ReadToEndAsync();
    File.AppendAllText(logPath, body + "\n---\n");

    ctx.Response.ContentType = "text/event-stream";
    // Only the step right after a tool result gets the plain answer: the tool result stays in the history of
    // later turns, so check the LAST message's role instead of searching the whole body.
    var lastRole = body.LastIndexOf("\"role\":\"", StringComparison.Ordinal);
    var lastIsTool = lastRole >= 0 && body.AsSpan(lastRole).StartsWith("\"role\":\"tool\"");
    if (body.Contains("future sessions should know", StringComparison.Ordinal))
    {
        await Text(ctx, "Nothing to learn.");
    }
    else if (lastIsTool)
    {
        await Text(ctx, "Done.");
    }
    else if (body.Contains("TWOQ", StringComparison.Ordinal))
    {
        const string args = """{"questions":[{"question":"Which database?","options":["SQLite","Postgres"]},{"question":"Which UI?","options":["Vue","Avalonia"]}]}""";
        await ToolCall(ctx, "call_q2", args);
    }
    else
    {
        const string args = """{"questions":[{"question":"Which approach?","options":["Option A","Option B"]}]}""";
        await ToolCall(ctx, "call_q1", args);
    }
    await ctx.Response.WriteAsync("data: [DONE]\n\n");
});

static async Task Text(HttpContext ctx, string text)
{
    await ctx.Response.WriteAsync($"data: {{\"choices\":[{{\"index\":0,\"delta\":{{\"content\":\"{Esc(text)}\"}}}}]}}\n\n");
    await ctx.Response.WriteAsync("data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n");
}

static async Task ToolCall(HttpContext ctx, string id, string arguments)
{
    await ctx.Response.WriteAsync($"data: {{\"choices\":[{{\"index\":0,\"delta\":{{\"tool_calls\":[{{\"index\":0,\"id\":\"{id}\",\"function\":{{\"name\":\"question\",\"arguments\":\"\"}}}}]}}}}]}}\n\n");
    await ctx.Response.WriteAsync($"data: {{\"choices\":[{{\"index\":0,\"delta\":{{\"tool_calls\":[{{\"index\":0,\"function\":{{\"arguments\":\"{Esc(arguments)}\"}}}}]}}}}]}}\n\n");
    await ctx.Response.WriteAsync("data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n");
}

static string Esc(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");

app.Logger.LogInformation("Question provider on {Url}", "http://127.0.0.1:5398");
app.Run("http://127.0.0.1:5398");
