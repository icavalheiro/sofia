#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0

// Fake OpenAI-compatible endpoint that never makes progress: every step repeats the same `read` call, so the
// loop guard of the harness must stop the run and ask the user. Used only for manual UI verification.

using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
var call = 0;
const string models = """{"object":"list","data":[{"id":"loop-model","object":"model","context_length":32768}]}""";

app.MapGet("/v1/models", () => Results.Content(models, "application/json"));

app.MapPost("/v1/chat/completions", async (HttpContext ctx) =>
{
    using var reader = new StreamReader(ctx.Request.Body);
    var body = await reader.ReadToEndAsync();
    var mode = body.Contains("THINKLOOP", StringComparison.Ordinal) ? "think" : "tools";
    var id = $"call_{Interlocked.Increment(ref call)}";
    ctx.Response.ContentType = "text/event-stream";
    if (mode == "think")
    {
        // One reasoning line repeated forever: the stream guard must cut it.
        for (var i = 0; i < 40; i++)
            await ctx.Response.WriteAsync("data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"I should read the file again.\\n\"}}]}\n\n");
        await ctx.Response.WriteAsync("data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n");
    }
    else
    {
        await ctx.Response.WriteAsync($"data: {{\"choices\":[{{\"index\":0,\"delta\":{{\"tool_calls\":[{{\"index\":0,\"id\":\"{id}\",\"function\":{{\"name\":\"read\",\"arguments\":\"\"}}}}]}}}}]}}\n\n");
        await ctx.Response.WriteAsync("data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"{\\\"path\\\":\\\"README.md\\\"}\"}}]}}]}\n\n");
        await ctx.Response.WriteAsync("data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n");
    }
    await ctx.Response.WriteAsync("data: [DONE]\n\n");
});

app.Logger.LogInformation("Looping provider on {Url}", "http://127.0.0.1:5399");
app.Run("http://127.0.0.1:5399");
