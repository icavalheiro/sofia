using System.Text;
using Sofia.Server.Data;
using Sofia.Server.Domain;
using Sofia.Server.Infrastructure;
using Sofia.Server.Providers;

namespace Sofia.Server.Agent;

/// <summary>
/// Names a fresh conversation with the session model: one tiny one-shot request built from the first user prompt (no
/// tools, no history, reasoning off). The conversation's first run awaits it before its own first request, so a
/// single-slot runtime (local models) serves the title before the reply instead of after it. The conversation keeps
/// the default title until the model answers, and falls back to the first line of the prompt when the call cannot
/// produce a name. Every conversation is named at most once.
/// </summary>
public sealed class ChatTitleService(
    SofiaDb db,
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

    /// <summary>
    /// How long the reply waits for the name before it goes ahead (the prompt's first line names the chat then). A cold
    /// local runtime can take a while to load the model, and that load serves the reply too.
    /// </summary>
    internal TimeSpan Wait { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The rules only: the prompt to name travels as the user message (data stays data, and this system message is the
    /// same for every conversation, so providers that cache prompt prefixes can reuse it). It has to hold against
    /// terse prompts (a bare <c>/update</c>, a greeting, a single word), where a model left to its own devices tends to
    /// answer the message or ask for context instead of naming the chat.
    /// </summary>
    public static readonly string SystemPrompt =
        "You are a specialist in naming chat windows of an AI harness based on user prompts. " +
        "The user message is the FIRST message of a new chat: your job is to name that chat after it, never to answer it. " +
        $"Reply with the title only: one line of at most {MaxTitleChars} characters, no quotes, no markdown, no explanation. " +
        "Never ask a question back and never refuse, however short or unclear the message is. " +
        "When it is a slash command (like /update), a greeting, a single word, code or a pasted error, still name the chat " +
        "after the topic it most likely starts. Write the title in the language of the message.";

    /// <summary>Session ids with a naming call in flight: a conversation is named once.</summary>
    private readonly Dictionary<string, Task> _naming = new();
    private readonly object _lock = new();

    /// <summary>
    /// Names the conversation once and returns the shared task of that call, which never throws. The first run awaits
    /// it before starting work; the event handler fires it in the background for a first message that never went
    /// through a run. Calling it again for the same conversation returns the call already in flight.
    /// </summary>
    public Task NameAsync(Session session, string prompt, CancellationToken ct = default)
    {
        var text = Text.NormalizeNewlines(prompt).Trim();
        if (text.Length == 0) return Task.CompletedTask;
        lock (_lock)
        {
            if (_naming.TryGetValue(session.Id, out var running)) return running;
            // Task.Run: the lock only guards the map, never the call itself (or a synchronous fallback write).
            var task = Task.Run(async () =>
            {
                try
                {
                    await NameOnceAsync(session, text, ct);
                }
                catch (Exception ex)
                {
                    log.LogDebug(ex, "Chat naming for session {Session} failed", session.Id);
                }
                finally
                {
                    // Only forget the call once it is over: a cancelled or shut-down attempt may name it again later.
                    lock (_lock) _naming.Remove(session.Id);
                }
            });
            _naming[session.Id] = task;
            return task;
        }
    }

    private async Task NameOnceAsync(Session session, string prompt, CancellationToken ct)
    {
        var stopping = lifetime.ApplicationStopping;
        string? title = null;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping);
        wait.CancelAfter(Wait);
        try
        {
            title = await AskAsync(session.Id, session.ModelId, prompt, wait.Token);
        }
        catch (OperationCanceledException)
        {
            // Timed out, aborted or shutting down: the first line of the prompt names the conversation below.
        }
        catch (Exception ex)
        {
            log.LogDebug(ex, "Chat naming call for session {Session} failed", session.Id);
        }
        if (ct.IsCancellationRequested || stopping.IsCancellationRequested) return;
        // The prompt names the conversation whenever the model could not.
        Apply(session, title ?? FirstLineTitle(prompt));
    }

    /// <summary>The deterministic title that was used before the model named conversations.</summary>
    internal static string FirstLineTitle(string prompt) => Text.FirstLine(prompt, MaxTitleChars).TrimEnd('…').Trim();

    /// <summary>Asks the session model for a name; null (never a throw) when it cannot answer something usable.</summary>
    private async Task<string?> AskAsync(string sessionId, string modelId, string prompt, CancellationToken ct)
    {
        if (providers.Resolve(modelId) is not { } resolved || !resolved.Provider.Enabled) return null;
        var model = resolved.Model;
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
            // A single-client runtime serves one stream at a time: hold the slot so nothing else decodes during the
            // naming call (the conversation's own run is waiting for this answer).
            if (providers.IsSingleClient(model.Id)) slot = await gate.AcquireSlotAsync(model.Id, sessionId, ct);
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

    /// <summary>
    /// Writes the title unless the conversation is gone or was renamed while the model was answering. The session
    /// object is the one the run owns (or the row the event handler loaded), so whoever saves it next keeps the title.
    /// </summary>
    private void Apply(Session session, string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return;
        try
        {
            if (session.Title != Session.Defaults.Title) return;
            // The persisted row is the shared truth: a rename through the API while the call was in flight landed there.
            var stored = db.Sessions.FindById(session.Id);
            if (stored is null || stored.Title != Session.Defaults.Title) return;
            session.Title = title;
            store.SaveSession(session);
        }
        catch (Exception ex)
        {
            log.LogDebug(ex, "Could not store the chat name of session {Session}", session.Id);
        }
    }
}
