using System.Text;
using Agent.Core.Llm;
using Agent.Core.Ports;

namespace Agent.Core.Agent;

/// <summary>
/// Keeps a long agent run inside a small model's context window (FR-4.3). When the last call used half the window or
/// more, the turns between the person's request and the newest steps are replaced by a short structured summary that
/// one extra model call writes. The system prompt, the request, and the newest turns stay word for word, and the tail
/// never starts in the middle of a tool round, so every tool result still follows the call it answers. A later
/// compaction updates the earlier summary instead of stacking a new one. When the summary call fails, a plain list of
/// the tool calls made so far takes its place, so the run can go on.
/// </summary>
public sealed class ContextCompactor(ILlmClient llm)
{
    /// <summary>Compaction starts when the last call used this share of the window.</summary>
    public const double Threshold = 0.5;

    /// <summary>How many of the newest turns stay word for word.</summary>
    public const int KeepLastTurns = 6;

    /// <summary>Marks the summary inside the request turn, so a later compaction finds and replaces it.</summary>
    public const string SummaryHeader = "[Progress so far. Earlier steps of this run were summarized to save context space:]";

    private const int MaxToolOutputInTranscript = 1500;
    private const int MaxTranscriptCharacters = 60_000;
    private const int MaxSummaryCharacters = 6000;

    private const string SummarizerPrompt =
        "You compress the working history of an AI agent so it can continue its task with less context. "
        + "Write a short summary with these headings: Goal, Constraints and preferences, Progress (what was done and the "
        + "results that matter), Key decisions, Relevant files, Next steps, Critical context (exact names, paths, values, "
        + "and errors the agent must not lose). Keep facts exact. Do not add anything that is not in the history. "
        + "Answer with the summary only.";

    /// <summary>True when the answer shows the conversation has filled at least <see cref="Threshold"/> of the window.</summary>
    public static bool ShouldCompact(ModelAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        var used = answer.ContextUsed > 0 ? answer.ContextUsed : answer.InputTokens;
        return answer.ContextTokens > 0 && used >= answer.ContextTokens * Threshold;
    }

    /// <summary>
    /// Compacts <paramref name="turns"/>. <paramref name="promptIndex"/> is the turn that holds the person's request.
    /// <paramref name="keepAlso"/> is state the summary must carry word for word, such as the run's todo list.
    /// Returns null when there is too little to compact.
    /// </summary>
    public async Task<CompactedTurns?> CompactAsync(
        IReadOnlyList<ChatTurn> turns,
        int promptIndex,
        string? keepAlso,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(turns);
        if (promptIndex < 0 || promptIndex >= turns.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(promptIndex));
        }

        var tailStart = TailStart(turns, promptIndex);
        if (tailStart is null)
        {
            return null;
        }

        var systemTurns = turns.TakeWhile(turn => turn.Role == "system").ToList();
        var (request, earlierSummary) = SplitRequest(turns[promptIndex].Content ?? string.Empty);

        // Everything that is not the system prompt, the request, or the tail is summarized, history before the request included.
        var middle = turns
            .Select((turn, index) => (turn, index))
            .Where(item => item.turn.Role != "system" && item.index != promptIndex && item.index < tailStart.Value)
            .Select(item => item.turn)
            .ToList();

        var summary = await SummarizeAsync(request, earlierSummary, middle, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(keepAlso))
        {
            summary += "\n\nCurrent todo list:\n" + keepAlso.Trim();
        }

        var requestTurn = turns[promptIndex] with { Content = request + "\n\n" + SummaryHeader + "\n" + summary };
        var compacted = new List<ChatTurn>(systemTurns) { requestTurn };
        compacted.AddRange(turns.Skip(tailStart.Value));
        return new CompactedTurns(compacted, systemTurns.Count, middle.Count);
    }

    /// <summary>
    /// The first turn of the kept tail: about <see cref="KeepLastTurns"/> from the end, moved back so it is not a tool
    /// result. Null when the tail would reach the request, which leaves nothing to summarize.
    /// </summary>
    private static int? TailStart(IReadOnlyList<ChatTurn> turns, int promptIndex)
    {
        var start = Math.Max(promptIndex + 1, turns.Count - KeepLastTurns);
        while (start > promptIndex + 1 && turns[start].Role == "tool")
        {
            start--;
        }

        if (start < turns.Count && turns[start].Role == "tool")
        {
            return null;
        }

        // Something before the tail, other than the request and the system prompt, must exist to be worth a call.
        var summarizable = turns.Take(start).Count(turn => turn.Role != "system") - 1;
        return summarizable >= 2 ? start : null;
    }

    private static (string Request, string? EarlierSummary) SplitRequest(string content)
    {
        var at = content.IndexOf(SummaryHeader, StringComparison.Ordinal);
        return at < 0
            ? (content, null)
            : (content[..at].TrimEnd(), content[(at + SummaryHeader.Length)..].Trim());
    }

    private async Task<string> SummarizeAsync(
        string request,
        string? earlierSummary,
        IReadOnlyList<ChatTurn> middle,
        CancellationToken cancellationToken)
    {
        var transcript = Transcript(request, earlierSummary, middle);
        try
        {
            var answer = await llm.ChatAsync(
                    [new ChatTurn("system", SummarizerPrompt), new ChatTurn("user", transcript)],
                    [],
                    cancellationToken)
                .ConfigureAwait(false);
            var text = answer.Text?.Trim();
            if (!string.IsNullOrEmpty(text))
            {
                return text.Length <= MaxSummaryCharacters ? text : text[..MaxSummaryCharacters] + " …";
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // No model could write the summary. The plain list below keeps the run going.
        }

        return Fallback(earlierSummary, middle);
    }

    private static string Transcript(string request, string? earlierSummary, IReadOnlyList<ChatTurn> middle)
    {
        var text = new StringBuilder();
        text.Append("The agent's task: ").AppendLine(request);
        if (!string.IsNullOrWhiteSpace(earlierSummary))
        {
            text.AppendLine().AppendLine("Summary of even earlier steps (update it, do not drop facts):").AppendLine(earlierSummary);
        }

        text.AppendLine().AppendLine("History to summarize:");
        foreach (var turn in middle)
        {
            var content = turn.Content ?? string.Empty;
            if (turn.Role == "tool" && content.Length > MaxToolOutputInTranscript)
            {
                content = content[..MaxToolOutputInTranscript] + " …";
            }

            if (!string.IsNullOrWhiteSpace(content))
            {
                text.Append(turn.Role).Append(": ").AppendLine(content.Trim());
            }

            foreach (var call in turn.ToolCalls ?? [])
            {
                text.Append("tool call: ").AppendLine(Describe(call));
            }
        }

        var all = text.ToString();
        return all.Length <= MaxTranscriptCharacters ? all : all[..MaxTranscriptCharacters] + "\n…";
    }

    private static string Fallback(string? earlierSummary, IReadOnlyList<ChatTurn> middle)
    {
        var text = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(earlierSummary))
        {
            text.AppendLine(earlierSummary);
        }

        text.AppendLine("Tool calls made in the summarized steps (their output was cleared; call a tool again if you need it):");
        foreach (var call in middle.SelectMany(turn => turn.ToolCalls ?? []))
        {
            text.Append("- ").AppendLine(Describe(call));
        }

        var all = text.ToString().TrimEnd();
        return all.Length <= MaxSummaryCharacters ? all : all[..MaxSummaryCharacters] + " …";
    }

    private static string Describe(ModelToolCall call)
    {
        var arguments = string.Join(", ", call.Arguments.Select(pair =>
            $"{pair.Key}={(pair.Value.Length <= 120 ? pair.Value : pair.Value[..120] + "…")}"));
        return $"{call.Name}({arguments})";
    }
}
