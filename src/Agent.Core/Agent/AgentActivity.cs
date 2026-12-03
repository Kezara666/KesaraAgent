using Agent.Core.Llm;
using Agent.Core.Ports;

namespace Agent.Core.Agent;

/// <summary>
/// One thing the agent did during a run, shown to the person while the run is going and kept with the task (FR-5.2).
/// Kind is <see cref="AgentActivity.Thinking"/>, <see cref="AgentActivity.Message"/>, or <see cref="AgentActivity.Tool"/>.
/// </summary>
public sealed record AgentStep(string Kind, string Text);

/// <summary>
/// How full the model's context was on the latest call: the prompt tokens the provider reported, the profile's context
/// size, and whether older tool output had to be shortened to fit. Limit is 0 when the size is unknown.
/// </summary>
public sealed record ContextUse(long Used, int Limit, bool Trimmed);

/// <summary>A snapshot of a run in progress: the steps so far and the latest context use.</summary>
public sealed record AgentProgress(IReadOnlyList<AgentStep> Steps, ContextUse? Context);

/// <summary>
/// Collects the steps of one run. Text is capped so a long run cannot grow the task without bound. Tool steps show the
/// tool name and short argument values; long values such as file content are shown only by their length.
/// </summary>
public sealed class AgentActivity
{
    public const string Thinking = "thinking";
    public const string Message = "message";
    public const string Tool = "tool";

    public const int MaxSteps = 150;
    public const int MaxTextCharacters = 3000;
    private const int MaxArgumentCharacters = 60;

    // Inputs that usually hold file content or long text. Only their length is shown.
    private static readonly HashSet<string> BulkInputs = new(StringComparer.Ordinal)
    {
        "content", "search", "replace", "text", "code", "body", "patch",
    };

    private readonly List<AgentStep> steps = [];

    // What the model has written so far in a reply that is still arriving. Shown after the steps until the reply ends.
    private ModelStreamUpdate? live;

    public ContextUse? Context { get; private set; }

    public IReadOnlyList<AgentStep> Steps => steps;

    /// <summary>The steps so far, followed by the reply in progress, if any.</summary>
    public AgentProgress Snapshot()
    {
        var all = steps.ToList();
        if (live is not null)
        {
            if (!string.IsNullOrWhiteSpace(live.Reasoning))
            {
                all.Add(new AgentStep(Thinking, Tail(live.Reasoning)));
            }

            if (!string.IsNullOrWhiteSpace(live.Text))
            {
                all.Add(new AgentStep(Message, Tail(live.Text)));
            }
        }

        return new AgentProgress(all, Context);
    }

    /// <summary>Shows a reply that is still arriving. The finished answer replaces it.</summary>
    public void SetLive(ModelStreamUpdate? update) => live = update;

    /// <summary>Records one model answer: its thinking, any text it said beside tool calls, and its context use.</summary>
    public void AddAnswer(ModelAnswer answer, bool includeText)
    {
        live = null;
        if (!string.IsNullOrWhiteSpace(answer.Reasoning))
        {
            Add(Thinking, answer.Reasoning);
        }

        if (includeText && !string.IsNullOrWhiteSpace(answer.Text))
        {
            Add(Message, answer.Text);
        }

        Context = new ContextUse(answer.ContextUsed > 0 ? answer.ContextUsed : answer.InputTokens, answer.ContextTokens, answer.ContextTrimmed);
    }

    /// <summary>Records a tool call and how it ended, for example "done", "failed: ...", or "waiting for approval".</summary>
    public void AddTool(ModelToolCall call, string outcome)
    {
        var arguments = string.Join(' ', call.Arguments.Select(pair => $"{pair.Key}={Describe(pair.Key, pair.Value)}"));
        Add(Tool, $"{call.Name}{(arguments.Length == 0 ? string.Empty : " " + arguments)} → {outcome}");
    }

    /// <summary>Records something the agent itself did, such as summarizing earlier steps to save context.</summary>
    public void AddNote(string text) => Add(Message, text);

    private void Add(string kind, string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length > MaxTextCharacters)
        {
            trimmed = trimmed[..MaxTextCharacters] + " …";
        }

        if (steps.Count >= MaxSteps)
        {
            // Keep the most recent steps. The first one records that earlier ones were dropped.
            steps.RemoveAt(1);
            steps[0] = new AgentStep(Message, "[Earlier steps were removed to keep this list short.]");
        }

        steps.Add(new AgentStep(kind, trimmed));
    }

    // A reply in progress can be long. Its newest part is what a person watching wants to see.
    private static string Tail(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= MaxTextCharacters ? trimmed : "… " + trimmed[^MaxTextCharacters..];
    }

    private static string Describe(string key, string value)
    {
        if (BulkInputs.Contains(key) || value.Contains('\n', StringComparison.Ordinal))
        {
            return $"({value.Length:N0} characters)";
        }

        var flat = value.Trim();
        return flat.Length <= MaxArgumentCharacters ? flat : flat[..MaxArgumentCharacters] + "…";
    }
}
