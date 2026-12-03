using Agent.Core.Agent;
using Agent.Core.Llm;
using Agent.Core.Ports;
using Xunit;

namespace Agent.Core.Tests.Agent;

public sealed class ContextCompactorTests
{
    [Theory]
    [InlineData(4000, 8000, true)]
    [InlineData(3999, 8000, false)]
    [InlineData(9000, 0, false)]
    public void FR43CompactionStartsAtHalfTheWindow(long used, int window, bool expected) =>
        Assert.Equal(expected, ContextCompactor.ShouldCompact(new ModelAnswer(null, [], used, 1, "p", ContextTokens: window)));

    [Fact]
    public async Task FR43MiddleOfTheRunIsSummarizedAndTheTailKeepsWholeToolRounds()
    {
        var model = new SummaryModel("Goal: count files. Progress: read a.txt.");
        var turns = LongRun(rounds: 6);

        var result = await new ContextCompactor(model).CompactAsync(turns, promptIndex: 1, keepAlso: "- [x] read a.txt", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("system", result.Turns[0].Role);
        var request = result.Turns[result.PromptIndex];
        Assert.StartsWith("count the files", request.Content, StringComparison.Ordinal);
        Assert.Contains("Progress: read a.txt.", request.Content, StringComparison.Ordinal);
        Assert.Contains("- [x] read a.txt", request.Content, StringComparison.Ordinal);
        Assert.True(result.Turns.Count < turns.Count);

        // The tail starts with an assistant turn, and every tool result answers a call in the kept turns.
        var tail = result.Turns.Skip(result.PromptIndex + 1).ToList();
        Assert.Equal("assistant", tail[0].Role);
        var callIds = tail.SelectMany(turn => turn.ToolCalls ?? []).Select(call => call.Id).ToHashSet();
        Assert.All(tail.Where(turn => turn.Role == "tool"), turn => Assert.Contains(turn.ToolCallId!, callIds));
    }

    [Fact]
    public async Task FR43ASecondCompactionUpdatesTheEarlierSummary()
    {
        var model = new SummaryModel("Second summary.");
        var compactor = new ContextCompactor(model);
        var first = await compactor.CompactAsync(LongRun(rounds: 6), 1, null, CancellationToken.None);
        var grown = first!.Turns.Concat(LongRun(rounds: 6).Skip(2)).ToList();

        var second = await compactor.CompactAsync(grown, first.PromptIndex, null, CancellationToken.None);

        var request = second!.Turns[second.PromptIndex].Content!;
        Assert.Equal(1, CountOf(request, ContextCompactor.SummaryHeader));
        Assert.Contains("Second summary.", request, StringComparison.Ordinal);
        Assert.Contains("Second summary.", model.LastTranscript, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR43WhenTheSummaryCallFailsAListOfCallsTakesItsPlace()
    {
        var result = await new ContextCompactor(new FailingModel()).CompactAsync(LongRun(rounds: 6), 1, null, CancellationToken.None);

        Assert.Contains("lookup(key=k1)", result!.Turns[result.PromptIndex].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR43AShortRunIsNotCompacted() =>
        Assert.Null(await new ContextCompactor(new SummaryModel("x")).CompactAsync(LongRun(rounds: 1), 1, null, CancellationToken.None));

    private static List<ChatTurn> LongRun(int rounds)
    {
        var turns = new List<ChatTurn> { new("system", "You are an agent."), new("user", "count the files") };
        for (var round = 1; round <= rounds; round++)
        {
            var id = $"c{round}";
            turns.Add(new ChatTurn("assistant", null, [new ModelToolCall(id, "lookup", new Dictionary<string, string> { ["key"] = $"k{round}" })]));
            turns.Add(new ChatTurn("tool", new string('x', 500), ToolCallId: id));
        }

        return turns;
    }

    private static int CountOf(string text, string part) =>
        (text.Length - text.Replace(part, string.Empty, StringComparison.Ordinal).Length) / part.Length;

    private sealed class SummaryModel(string summary) : ILlmClient
    {
        public string LastTranscript { get; private set; } = string.Empty;

        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ModelAnswer> ChatAsync(IReadOnlyList<ChatTurn> turns, IReadOnlyList<ModelTool> tools, CancellationToken cancellationToken)
        {
            Assert.Empty(tools);
            LastTranscript = turns[^1].Content!;
            return Task.FromResult(new ModelAnswer(summary, [], 1, 1, "p"));
        }
    }

    private sealed class FailingModel : ILlmClient
    {
        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ModelAnswer> ChatAsync(IReadOnlyList<ChatTurn> turns, IReadOnlyList<ModelTool> tools, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("no model");
    }
}
