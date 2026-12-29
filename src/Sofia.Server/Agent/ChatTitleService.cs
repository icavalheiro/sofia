using System.Collections.Concurrent;
using System.Text;
using Sofia.Server.Domain;
using Sofia.Server.Infrastructure;
using Sofia.Server.Providers;

namespace Sofia.Server.Agent;

/// <summary>
/// Names a fresh conversation with the session model: one tiny one-shot request built from the first user prompt (no
/// tools, no history, reasoning off). It runs in the background so the event dispatcher and the agent loop are never
/// blocked; the conversation keeps the default title until the model answers, and falls back to the first line of the
/// prompt when the call cannot produce a name. Every conversation is named at most once.
/// </summary>
public sealed class ChatTitleService(
    AgentService agents,
    SessionStore store,
    ProviderService providers,
    ModelGate gate,
    IHostApplicationLifetime lifetime,
    ILogger<ChatTitleService> log)
{
    public const int MaxTitleChars = 60;
    /// <summary>Cap on the prompt sent to the naming call: a pasted file must not turn a tiny call into a big one.</summary>
    public const int MaxPromptChars = 2000;
    /// <summary>
    /// Small answer budget: a title is ~20 tokens, but reasoning models that ignore the thinking switch spend some
    /// before answering, and a budget that cuts them off returns no title at all.
    /// </summary>
    private const int MaxAnswerTokens = 160;
    /// <summary>A single-client model names the chat once the first run ends; give up waiting after this long.</summary>
    private static readonly TimeSpan SingleClientWait = TimeSpan.FromMinutes(10);

    /// <summary>Session ids with a naming call in flight (or already applied): a conversation is named once.</summary>
    private readonly ConcurrentDictionary<string, byte> _started = new();

    /// <summary>
    /// The rules only: the user's prompt travels as the user message (data stays data, and this system message is the
    /// same for every conversation, so providers that cache prompt prefixes can reuse it).
    /// </summary>
    public static readonly string SystemPrompt =
        "You are a specialist in naming chat windows of an AI harness based on user prompts. " +
        $"Answer only with a single line, no more than {MaxTitleChars} characters name for a chat based on the prompt the user sends.";

    /// <summary>Starts naming the conversation in the background. Safe to call from any thread; never throws.</summary>
    public void Name(Session session, string prompt)
    {
        var text = Text.NormalizeNewlines(prompt).Trim();
        if (text.Length == 0) return;
        if (!_started.TryAdd(session.Id, 0)) return;
        var modelId = session.ModelId;
        _ = Task.Run(() => RunAsync(session.Id, modelId, text));
    }

    private async Task RunAsync(string sessionId, string modelId, string prompt)
    {
        var ct = lifetime.ApplicationStopping;
        string? title = null;
        try
        {
            title = await AskAsync(sessionId, modelId, prompt, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogDebug(ex, "Chat naming call for session {Session} failed", sessionId);
        }
        try
        {
            if (ct.IsCancellationRequested) return;
            // The prompt names the conversation whenever the model could not.
            Apply(sessionId, title ?? FirstLineTitle(prompt));
        }
        finally
        {
            _started.TryRemove(sessionId, out _);
        }
    }

    /// <summary>The deterministic title that was used before the model named conversations.</summary>
    internal static string FirstLineTitle(string prompt) => Text.FirstLine(prompt, MaxTitleChars).TrimEnd('…').Trim();

    /// <summary>Asks the session model for a name; null (never a throw) when it cannot answer something usable.</summary>
    private async Task<string?> AskAsync(string sessionId, string modelId, string prompt, CancellationToken ct)
    {
        if (providers.Resolve(modelId) is not { } resolved || !resolved.Provider.Enabled) return null;
        var model = resolved.Model;
        var singleClient = providers.IsSingleClient(model.Id);

        // A single-client runtime serves one stream at a time and re-processes its context on every switch: let the
        // conversation's reply run first, so naming never delays or interrupts it. A run paused on a permission or
        // question card is not streaming (the runtime is free), so the chat gets named while the user decides.
        if (singleClient)
        {
            var deadline = DateTime.UtcNow + SingleClientWait;
            while (IsStreaming(sessionId))
            {
                if (DateTime.UtcNow >= deadline) return null;
                await Task.Delay(250, ct);
            }
        }

        var request = new ChatRequest
        {
            Model = model.ModelId,
            System = SystemPrompt,
            Messages = [ChatMessage.UserText(prompt.Length > MaxPromptChars ? prompt[..MaxPromptChars] : prompt)],
            Reasoning = "off",
            MaxTokens = Math.Min(MaxAnswerTokens, model.MaxOutput),
            ModelSupportsReasoning = false,
            SessionId = sessionId,
        };
        var answer = new StringBuilder();
        IDisposable? slot = null;
        try
        {
            if (singleClient) slot = await gate.AcquireSlotAsync(model.Id, sessionId, ct);
            await foreach (var ev in providers.CreateClient(resolved.Provider, model.ModelId).StreamAsync(request, ct))
                if (ev is TextDelta delta) answer.Append(delta.Text);
        }
        finally
        {
            slot?.Dispose();
        }
        return Clean(answer.ToString());
    }

    /// <summary>
    /// True while the session's run is live and may be streaming. A run paused on a permission or question card is
    /// still live but the runtime is free, so it does not count.
    /// </summary>
    private bool IsStreaming(string sessionId)
    {
        if (!agents.IsActive(sessionId)) return false;
        try
        {
            return agents.Load(sessionId).Session.Status is SessionStatus.Working or SessionStatus.Waiting;
        }
        catch (NotFoundException)
        {
            // The conversation was deleted meanwhile; Apply will find nothing left to name.
            return false;
        }
    }

    /// <summary>
    /// Reduces a model answer to one short title line: the first non-empty line without markdown markers, quotes or a
    /// "Title:" prefix, internal whitespace collapsed and capped at <see cref="MaxTitleChars"/> on a word boundary.
    /// </summary>
    internal static string? Clean(string answer)
    {
        foreach (var raw in answer.Split('\n'))
        {
            var line = raw.Trim().TrimStart('#', '-', '*', '>', ' ').Trim();
            if (line.StartsWith("Title:", StringComparison.OrdinalIgnoreCase)) line = line[6..].Trim();
            line = line.Trim('"', '\'', '`', '*', '_', ' ');
            line = string.Join(' ', line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (line.Length == 0) continue;
            return line.Length > MaxTitleChars ? Shorten(line) : line;
        }
        return null;
    }

    private static string Shorten(string line)
    {
        var cut = line[..MaxTitleChars];
        var space = cut.LastIndexOf(' ');
        if (space >= MaxTitleChars / 2) cut = cut[..space];
        return cut.TrimEnd(' ', ',', ';', ':', '-', '.', '…');
    }

    /// <summary>Writes the title unless the conversation is gone or was renamed while the call was in flight.</summary>
    private void Apply(string sessionId, string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return;
        try
        {
            // While a run is active it owns the live session object, so its later saves keep the title.
            var session = agents.Load(sessionId).Session;
            if (session.Title != Session.Defaults.Title) return;
            session.Title = title;
            store.SaveSession(session);
        }
        catch (NotFoundException)
        {
            // The conversation was deleted while the model was naming it.
        }
    }
}
