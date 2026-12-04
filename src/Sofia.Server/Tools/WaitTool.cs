using System.Text.Json.Nodes;
using Sofia.Server.Context;

namespace Sofia.Server.Tools;

/// <summary>
/// Waits: either pauses for a short, bounded amount of time (waiting on a process, a deploy or a rate limit), or
/// awaits subagents started with <c>task {background:true}</c> and returns their reports. The subagent branch delegates
/// to <see cref="IToolHost.WaitSubagentsAsync"/>, the same implementation the `agents` tool uses, so the two tools can
/// never disagree. Both waits are cancellable through the run's cancellation token.
/// </summary>
public sealed class WaitTool : ITool
{
    private const int MaxSeconds = 600;
    private const int MaxAgentSeconds = 1800;
    private const int DefaultAgentSeconds = 300;

    public string Name => "wait";
    public string Description =>
        "Wait before continuing. Sleep for `seconds`, or — when you started subagents with `task {background:true}` — " +
        "await them: pass their ids in `agents` (omit it to await every running subagent) and get one line per " +
        "subagent with its final report, or 'still running' when the timeout expires. Use it to pause between retries, " +
        "wait for a process or deploy to settle, or collect background subagents. Cancellable.";
    public ToolKind Kind => ToolKind.Read;
    public JsonObject Parameters => Schema.Object(
        ("seconds", Schema.Integer($"Number of seconds to wait (1-{MaxSeconds}); 0 returns immediately. With `agents` it is the default timeout instead of a separate sleep."), false),
        ("agents", Schema.Array("Subagent ids to await (as returned by `task {background:true}`). Present but empty awaits every running subagent; omit it to sleep instead.", new JsonObject { ["type"] = "string" }), false),
        ("any", Schema.Boolean("Return as soon as one of the listed subagents finishes instead of waiting for all (default false)."), false),
        ("timeout", Schema.Integer($"Maximum seconds to await the subagents (default: `seconds`, else {DefaultAgentSeconds}; max {MaxAgentSeconds})."), false));

    public string Summarize(JsonObject args)
    {
        var ids = ParseIds(args);
        if (ids is not null)
            return ids.Count == 0 ? "agents all" : $"agents {ids.Count}" + (Args.Bool(args, "any") ? " any" : "");
        return Args.Int(args, "seconds") is int s ? $"{s}s" : "";
    }

    public async Task<ToolResult> ExecuteAsync(ToolContext ctx, JsonObject args, CancellationToken ct)
    {
        var raw = Args.Optional(args, "seconds", "duration", "delay", "sec", "secs");
        int? seconds = null;
        if (raw is not null)
        {
            if (!int.TryParse(raw, out var parsed))
            {
                if (!double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d))
                    return ToolResult.Fail($"Invalid number of seconds '{raw}'.");
                parsed = (int)Math.Round(d);
            }
            if (parsed < 0) return ToolResult.Fail("seconds must be non-negative.");
            seconds = parsed;
        }

        var ids = ParseIds(args);
        if (ids is not null) return await AwaitAgentsAsync(ctx, args, ids, seconds, ct);

        if (seconds is null)
            return ToolResult.Fail("Missing required argument: pass `seconds`, or `agents` to wait for background subagents.");
        if (seconds == 0) return ToolResult.Ok("Nothing to wait for (0 seconds).");

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(seconds.Value, 1, MaxSeconds)), ct);
        }
        catch (OperationCanceledException)
        {
            return ToolResult.Fail("Wait cancelled.");
        }

        return ToolResult.Ok($"Waited {Math.Clamp(seconds.Value, 1, MaxSeconds)} second(s).");
    }

    /// <summary>Waits for the subagents through the run host, which owns their completion tasks and their reports.</summary>
    private static async Task<ToolResult> AwaitAgentsAsync(ToolContext ctx, JsonObject args, List<string> ids, int? seconds, CancellationToken ct)
    {
        if (ctx.Host is null) return ToolResult.Fail("Subagents are not available in this session.");

        // `timeout` wins, then `seconds` (same call, two names for the same bound), then the documented default.
        var timeout = Args.Int(args, "timeout") ?? seconds ?? DefaultAgentSeconds;
        timeout = Math.Clamp(timeout <= 0 ? DefaultAgentSeconds : timeout, 1, MaxAgentSeconds);
        var any = Args.Bool(args, "any");

        try
        {
            // An empty list means "every tracked subagent": the host reads a null id list that way.
            var reports = await ctx.Host.WaitSubagentsAsync(ctx, ids.Count == 0 ? null : ids, any, timeout, ct);
            return ToolResult.Ok(reports);
        }
        catch (OperationCanceledException)
        {
            return ToolResult.Fail("Wait cancelled.");
        }
    }

    /// <summary>
    /// The ids to await, or null when the call is a plain sleep. Accepts `agents` (and the usual aliases) as a JSON
    /// array of strings, a single comma/whitespace separated string, or an array of objects carrying an `id`, because
    /// small models do not always follow the schema.
    /// </summary>
    private static List<string>? ParseIds(JsonObject args)
    {
        JsonNode? node = null;
        foreach (var key in new[] { "agents", "ids", "subagents", "wait_for", "agent_ids" })
        {
            if (args[key] is { } found) { node = found; break; }
        }
        if (node is null) return null;

        var ids = new List<string>();
        switch (node)
        {
            case JsonArray array:
                foreach (var item in array)
                {
                    if (item is JsonValue entry && entry.TryGetValue<string>(out var s)) Add(s);
                    else if (item is JsonObject obj)
                    {
                        if (obj["id"] is JsonValue idValue && idValue.TryGetValue<string>(out var id)) Add(id);
                        else if (obj["value"] is JsonValue nameValue && nameValue.TryGetValue<string>(out var name)) Add(name);
                    }
                }
                break;
            case JsonValue single when single.TryGetValue<string>(out var text):
                Add(text);
                break;
            case JsonObject o when o["id"] is JsonValue objectId && objectId.TryGetValue<string>(out var only):
                Add(only);
                break;
        }
        return ids;

        void Add(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            foreach (var part in value.Split([',', ';', ' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (!ids.Contains(part, StringComparer.Ordinal)) ids.Add(part);
        }
    }
}
