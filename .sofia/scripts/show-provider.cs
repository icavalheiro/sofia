#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:property JsonSerializerIsReflectionEnabledByDefault=true

// Fake OpenAI-compatible endpoint for the show_user smoke test: answers a prompt containing SHOW_GALLERY with a
// show_user call presenting a local PNG, a local HTML page and inline HTML, then answers "Done." once the tool
// result arrives. Used only for manual UI verification.

using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
const string models = """{"object":"list","data":[{"id":"show-model","object":"model","context_length":32768}]}""";

app.MapGet("/v1/models", () => Results.Content(models, "application/json"));

app.MapPost("/v1/chat/completions", async (HttpContext ctx) =>
{
    using var reader = new StreamReader(ctx.Request.Body);
    var body = await reader.ReadToEndAsync();

    ctx.Response.ContentType = "text/event-stream";
    var lastRole = body.LastIndexOf("\"role\":\"", StringComparison.Ordinal);
    var lastIsTool = lastRole >= 0 && body.AsSpan(lastRole).StartsWith("\"role\":\"tool\"");

    if (lastIsTool)
    {
        await WriteLine(ctx, JsonSerializer.Serialize(new
        {
            choices = new[] { new { index = 0, delta = new { content = "Done." } } },
        }));
        await WriteLine(ctx, """{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""");
    }
    else if (body.Contains("SHOW_DOCS", StringComparison.Ordinal))
    {
        var arguments = JsonSerializer.Serialize(new
        {
            items = new object[]
            {
                new { path = "notes.txt", title = "Release notes", caption = "Plain text file" },
                new { path = "guide.md", title = "Markdown guide", caption = "Rendered or source" },
            },
        });
        await WriteToolCall(ctx, arguments);
    }
    else
    {
        const string inlineHtml = """
            <!doctype html>
            <html lang="en">
            <head>
              <meta charset="utf-8">
              <title>Inline presentation</title>
              <style>
                html,body{margin:0;height:100%;font-family:system-ui,sans-serif;background:#0f1419;color:#f5efe6}
                .wrap{min-height:100%;display:grid;place-items:center;background:radial-gradient(circle at 30% 20%,#3a2a1f,#0f1419 65%)}
                .card{max-width:40rem;padding:3rem;border:1px solid rgba(255,255,255,.16);border-radius:1.5rem;background:rgba(255,255,255,.06);text-align:center;box-shadow:0 30px 80px rgba(0,0,0,.5)}
                h1{margin:0 0 .75rem;font-size:2.4rem;color:#e8b88d}
                p{margin:0;font-size:1.05rem;line-height:1.6;color:#d7d0c8}
              </style>
            </head>
            <body>
              <div class="wrap"><div class="card"><h1>Inline HTML works</h1><p>This page came from the <code>html</code> argument of <code>show_user</code> and renders inside the sandboxed popup frame.</p></div></div>
            </body>
            </html>
            """;
        var arguments = JsonSerializer.Serialize(new
        {
            items = new object[]
            {
                new { path = "chart.png", title = "Quarterly chart", caption = "Revenue by quarter" },
                new { path = "page.html", title = "Generated page", caption = "Local HTML with relative CSS" },
                new { html = inlineHtml, title = "Inline HTML", caption = "Sandboxed inline page" },
            },
        });
        await WriteToolCall(ctx, arguments);
    }
    await ctx.Response.WriteAsync("data: [DONE]\n\n");
});

app.Logger.LogInformation("Show provider on http://127.0.0.1:5397");
app.Run("http://127.0.0.1:5397");

static async Task WriteToolCall(HttpContext ctx, string arguments)
{
    await WriteLine(ctx, JsonSerializer.Serialize(new
    {
        choices = new[]
        {
            new
            {
                index = 0,
                delta = new
                {
                    tool_calls = new[]
                    {
                        new { index = 0, id = "call_show", type = "function", function = new { name = "show_user", arguments = "" } },
                    },
                },
            },
        },
    }));
    await WriteLine(ctx, JsonSerializer.Serialize(new
    {
        choices = new[]
        {
            new
            {
                index = 0,
                delta = new
                {
                    tool_calls = new[]
                    {
                        new { index = 0, function = new { arguments } },
                    },
                },
            },
        },
    }));
    await WriteLine(ctx, """{"choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}""");
}

static Task WriteLine(HttpContext ctx, string json) => ctx.Response.WriteAsync($"data: {json}\n\n");
