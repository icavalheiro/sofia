using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Sofia.Server.Browser;

/// <summary>
/// One browser window Sofia launched, as the agent sees it when it wants to take control: which conversation owns
/// it, how it can be reached and whether it is being driven right now.
/// </summary>
public sealed record BrowserWindowInfo
{
    public string SessionId { get; init; } = "";
    public string Engine { get; init; } = "";
    public int Pid { get; init; }
    public int Port { get; init; }
    /// <summary>The DevTools endpoint answers: the window exists and can be attached to.</summary>
    public bool Live { get; init; }
    /// <summary>A tool call is running against it in this server process.</summary>
    public bool Busy { get; init; }
    public string ProfileDir { get; init; } = "";
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset LastUsedAt { get; init; }
    public string? Url { get; init; }
    public string? Title { get; init; }
}

/// <summary>What the <c>attach</c> action was asked to take over.</summary>
public enum BrowserTargetKind
{
    /// <summary>Any claimable window, newest first.</summary>
    Latest,
    Session,
    Port,
}

public readonly record struct BrowserTarget(BrowserTargetKind Kind, string? SessionId, int Port)
{
    public string Describe() => Kind switch
    {
        BrowserTargetKind.Session => $"conversation {SessionId}",
        BrowserTargetKind.Port => $"port {Port}",
        _ => "the most recent window",
    };
}

/// <summary>
/// Rules for taking a window from another conversation, kept pure so they are testable without a browser: a window
/// can be claimed when it is live and either its conversation is gone or that conversation is not driving it and has
/// not done so for <see cref="ClaimGrace"/>.
/// </summary>
public static class BrowserWindows
{
    /// <summary>How long after its last tool call a conversation's window counts as idle.</summary>
    public static readonly TimeSpan ClaimGrace = TimeSpan.FromSeconds(30);

    public static BrowserWindowInfo Into(
        string profileDir,
        BrowserInstance instance,
        BrowserSession? tracked,
        bool live,
        DateTimeOffset now,
        string? url = null,
        string? title = null)
    {
        var lastUsed = tracked?.LastAgentCallAt ?? instance.StartedAt;
        return new BrowserWindowInfo
        {
            SessionId = tracked?.Id ?? instance.SessionId,
            Engine = tracked?.EngineId ?? instance.Engine,
            Pid = instance.Pid,
            Port = instance.Port > 0 ? instance.Port : 0,
            Live = live,
            Busy = tracked?.Busy ?? false,
            ProfileDir = profileDir,
            StartedAt = instance.StartedAt,
            LastUsedAt = lastUsed,
            Url = url,
            Title = title,
        };
    }

    /// <summary>
    /// Whether this conversation may take the window over. <paramref name="ownerExists"/> is false when the owning
    /// conversation was deleted (an orphan window: nobody can be driving it, so it is adopted).
    /// </summary>
    public static bool CanTakeOver(BrowserWindowInfo window, bool ownerExists, DateTimeOffset now, out string? refusal)
    {
        refusal = null;
        if (!window.Live)
        {
            refusal = $"The window of {window.SessionId} is not running any more.";
            return false;
        }
        // Busy comes first: a window being driven right now must not be claimed even when its conversation row is
        // gone (two agents would fight over one page and the claim would block on the window's gate).
        if (window.Busy)
        {
            refusal = $"Conversation {window.SessionId} is driving that window right now; ask it to finish (or stop it) and try again.";
            return false;
        }
        if (!ownerExists) return true;
        var idle = now - window.LastUsedAt;
        if (idle < ClaimGrace)
        {
            refusal = $"Conversation {window.SessionId} used that window {Math.Max(1, (int)idle.TotalSeconds)}s ago. " +
                      "Wait until it has been idle for " + (int)ClaimGrace.TotalSeconds + "s, or open your own window.";
            return false;
        }
        return true;
    }

    /// <summary>
    /// Parses the <c>target</c> argument: empty or <c>latest</c> takes the newest claimable window,
    /// <c>session:&lt;id&gt;</c> (or a bare <c>ses_…</c> id) a specific conversation's window, <c>port:&lt;n&gt;</c>
    /// (or a bare number) a specific window by its debug port.
    /// </summary>
    public static BrowserTarget ParseTarget(string? target)
    {
        var text = (target ?? "").Trim();
        if (text.Length == 0 || text.Equals("latest", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("auto", StringComparison.OrdinalIgnoreCase) || text.Equals("any", StringComparison.OrdinalIgnoreCase))
            return new BrowserTarget(BrowserTargetKind.Latest, null, 0);
        if (text.StartsWith("session:", StringComparison.OrdinalIgnoreCase))
            return SessionTarget(text["session:".Length..]);
        if (text.StartsWith("conversation:", StringComparison.OrdinalIgnoreCase))
            return SessionTarget(text["conversation:".Length..]);
        if (text.StartsWith("port:", StringComparison.OrdinalIgnoreCase))
            return PortTarget(text["port:".Length..]);
        if (text.StartsWith("ses_", StringComparison.Ordinal)) return SessionTarget(text);
        return PortTarget(text);

        static BrowserTarget SessionTarget(string id)
        {
            id = id.Trim();
            if (id.Length == 0) throw new ArgumentException("attach target 'session:' needs a conversation id, e.g. session:ses_abc.");
            return new BrowserTarget(BrowserTargetKind.Session, id, 0);
        }

        static BrowserTarget PortTarget(string raw)
        {
            if (!int.TryParse(raw.Trim(), out var port) || port is <= 0 or > 65_535)
                throw new ArgumentException(
                    $"'{raw}' is not an attach target. Use nothing (latest window), session:<id> or port:<n>.");
            return new BrowserTarget(BrowserTargetKind.Port, null, port);
        }
    }

    /// <summary>A compact table for the <c>windows</c> action and for refusal messages.</summary>
    public static string Describe(IReadOnlyList<BrowserWindowInfo> windows, string? requesterSessionId, DateTimeOffset now)
    {
        if (windows.Count == 0) return "No browser window is open for this Sofia data dir.";
        var sb = new StringBuilder();
        sb.AppendLine($"{windows.Count} browser window(s) known to this Sofia data dir:");
        foreach (var window in windows)
        {
            var owner = window.SessionId == requesterSessionId ? "this conversation" : window.SessionId;
            var state = !window.Live ? "closed"
                : window.Busy ? "in use"
                : now - window.LastUsedAt < ClaimGrace ? "recently used"
                : "idle";
            sb.Append($"- {owner} · {window.Engine} · {(window.Port > 0 ? $"port {window.Port}" : "no debug port")} · {state}");
            if (window.Pid > 0) sb.Append($" · pid {window.Pid}");
            if (window.Title is { Length: > 0 }) sb.Append($" · \"{window.Title}\"");
            if (window.Url is { Length: > 0 }) sb.Append($" · {window.Url}");
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>The page each window is showing, read straight from the DevTools HTTP endpoint (no CDP session).</summary>
    public static IReadOnlyList<(string Url, string Title)> ReadTargets(int port)
    {
        var found = new List<(string, string)>();
        if (port <= 0 || port > 65_535) return found;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(900) };
            var json = http.GetStringAsync($"http://127.0.0.1:{port}/json/list").GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return found;
            foreach (var target in doc.RootElement.EnumerateArray())
            {
                if (target.TryGetProperty("type", out var type) && type.GetString() != "page") continue;
                var url = target.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                var title = target.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                found.Add((url, title));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
                                      or OperationCanceledException or InvalidOperationException or NotSupportedException)
        {
            // The window went away between the endpoint check and this read.
        }
        return found;
    }
}
