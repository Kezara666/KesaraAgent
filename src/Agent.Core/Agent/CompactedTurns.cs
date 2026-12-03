using Agent.Core.Llm;

namespace Agent.Core.Agent;

/// <summary>
/// A conversation after compaction: the new turns, where the request turn now sits, and how many turns the summary
/// replaced.
/// </summary>
public sealed record CompactedTurns(IReadOnlyList<ChatTurn> Turns, int PromptIndex, int SummarizedTurns);
