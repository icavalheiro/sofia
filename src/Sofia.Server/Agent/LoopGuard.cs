using Sofia.Server.Domain;
using Sofia.Server.Infrastructure;

namespace Sofia.Server.Agent;

/// <summary>What tripped the loop guard.</summary>
public enum LoopKind
{
    /// <summary>The same tool step ran again without any file change in between.</summary>
    Tools,

    /// <summary>A line (or sentence) of one streamed reply repeated far too often.</summary>
    Stream,
}

/// <summary>Evidence of a repetition loop, rendered into the card the user answers.</summary>
/// <param name="Kind">Which detector fired.</param>
/// <param name="Fingerprint">Step signature for <see cref="LoopKind.Tools"/>; empty for a stream loop.</param>
/// <param name="Summary">What repeated, short enough for a one-line card.</param>
/// <param name="Repeats">How often it repeated (the current step included, for tools).</param>
public sealed record LoopSignal(LoopKind Kind, string Fingerprint, string Summary, int Repeats);

/// <summary>
/// Detects a model stuck repeating itself and lets the run stop before it pays for the repetition again. Two signals
/// are tracked per run:
/// <list type="bullet">
/// <item>the same tool step (same names and arguments) repeated without a file change in between — the run asks before
/// the step executes for the <c>toolRepeats</c>-th time;</item>
/// <item>one line or sentence repeating inside a single streamed reply — the stream is cut as soon as the fragment is
/// seen <c>streamRepeats</c> times.</item>
/// </list>
/// The class is plain state + pure functions: no I/O, so the policy is unit-testable and the runner only wires it.
/// </summary>
public sealed class LoopGuard(int toolRepeats, int streamRepeats, bool enabled = true)
{
    /// <summary>Steps kept in the sliding window; long enough for a short alternating cycle (A, B, A, B…) to be seen.</summary>
    private const int Window = 12;

    /// <summary>Fragments shorter than this are too generic to call a loop ("ok", "Done", "I will").</summary>
    private const int MinFragment = 16;

    /// <summary>Characters of a streamed reply the detectors look at (enough for 20 fragments of ~200 characters).</summary>
    private const int StreamWindow = 4_000;

    /// <summary>How many trailing lines/sentences are compared with the last one.</summary>
    private const int FragmentWindow = 20;

    private readonly List<string> _steps = [];
    private readonly Dictionary<string, int> _acknowledged = new(StringComparer.Ordinal);

    public bool Enabled { get; } = enabled;

    /// <summary>Identical steps without a file change that trigger the card (clamped to 2–10).</summary>
    public int ToolRepeats { get; } = Math.Clamp(toolRepeats, 2, 10);

    /// <summary>Repetitions of one fragment inside a streamed reply that cut the stream (clamped to 3–50).</summary>
    public int StreamRepeats { get; } = Math.Clamp(streamRepeats, 3, 50);

    /// <summary>Signature of a step: its calls in a stable order, so the same step always hashes the same.</summary>
    public static string Fingerprint(IReadOnlyList<ToolCall> calls) =>
        Text.Sha256(string.Join("\n", calls.Select(c => c.Name + "\u0000" + c.Arguments).OrderBy(x => x, StringComparer.Ordinal)));

    /// <summary>
    /// The signal for a step about to run (`null` when it is not a repetition). Does not record the step: the runner
    /// decides first whether the user wants to continue.
    /// </summary>
    public LoopSignal? Check(IReadOnlyList<ToolCall> calls)
    {
        if (!Enabled || calls.Count == 0) return null;
        var fingerprint = Fingerprint(calls);
        // Counting the step about to run: the card appears before that repetition is executed.
        var seen = Count(fingerprint) + 1;
        var acknowledged = _acknowledged.GetValueOrDefault(fingerprint);
        if (seen < ToolRepeats || seen - acknowledged < ToolRepeats) return null;
        return new LoopSignal(LoopKind.Tools, fingerprint, Describe(calls), seen);
    }

    /// <summary>
    /// Records an executed step. A step that changed files — or any user input — ends the loop: the window and the
    /// acknowledgements are dropped, so an edit→run→edit cycle never trips the guard.
    /// </summary>
    public void Record(IReadOnlyList<ToolCall> calls, bool progress)
    {
        if (!Enabled || calls.Count == 0) return;
        if (progress)
        {
            Reset();
            return;
        }
        _steps.Add(Fingerprint(calls));
        if (_steps.Count > Window) _steps.RemoveRange(0, _steps.Count - Window);
    }

    /// <summary>The user chose to continue: ask again only after another full run of repeats (3, 6, 9 …).</summary>
    public void Acknowledge(LoopSignal signal)
    {
        if (signal.Kind != LoopKind.Tools) return;
        _acknowledged[signal.Fingerprint] = signal.Repeats;
    }

    /// <summary>Forgets everything: a new turn or a new user message is judged on its own merits.</summary>
    public void Reset()
    {
        _steps.Clear();
        _acknowledged.Clear();
    }

    /// <summary>
    /// The trailing line — or sentence, for models that never emit a newline — that already appears
    /// <paramref name="repeats"/> times among the last <see cref="FragmentWindow"/> fragments of <paramref name="buffer"/>.
    /// Only the last <see cref="StreamWindow"/> characters are inspected, so the check stays cheap on every chunk.
    /// </summary>
    public static string? RepeatedTail(string buffer, int repeats, out int occurrences)
    {
        occurrences = 0;
        if (string.IsNullOrEmpty(buffer) || repeats < 2 || buffer.Length < repeats * MinFragment) return null;
        var tail = buffer.Length > StreamWindow ? buffer[^StreamWindow..] : buffer;
        var line = Repeated(tail.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), repeats, out occurrences);
        if (line is not null) return line;
        return Repeated(Sentences(tail), repeats, out occurrences);
    }

    private static string? Repeated(string[] fragments, int repeats, out int occurrences)
    {
        occurrences = 0;
        if (fragments.Length < repeats) return null;
        var last = fragments[^1];
        if (last.Length < MinFragment) return null;
        var window = fragments.Length > FragmentWindow ? fragments[^FragmentWindow..] : fragments;
        var count = 0;
        foreach (var fragment in window)
            if (fragment == last) count++;
        if (count < repeats) return null;
        occurrences = count;
        return last.Length > 120 ? last[..120] + "…" : last;
    }

    /// <summary>Splits a blob into trimmed sentences; used when a reply has no line breaks at all.</summary>
    private static string[] Sentences(string text)
    {
        var parts = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('.' or '!' or '?')) continue;
            if (i + 1 < text.Length && !char.IsWhiteSpace(text[i + 1])) continue;
            Add(text.AsSpan(start, i - start + 1));
            start = i + 1;
        }
        Add(text.AsSpan(start));
        return [.. parts];

        void Add(ReadOnlySpan<char> span)
        {
            var trimmed = span.Trim();
            if (trimmed.Length > 0) parts.Add(trimmed.ToString());
        }
    }

    private int Count(string fingerprint)
    {
        var count = 0;
        foreach (var step in _steps)
            if (step == fingerprint) count++;
        return count;
    }

    /// <summary>What the repeated step did, for the card: the tool call summaries, trimmed to one line.</summary>
    private static string Describe(IReadOnlyList<ToolCall> calls)
    {
        var what = string.Join(", ", calls.Select(c => string.IsNullOrWhiteSpace(c.Summary) ? c.Name : c.Summary));
        return what.Length > 120 ? what[..120] + "…" : what;
    }
}
