using Agent.Core.Llm;
using Agent.Core.Tests.Fakes;
using Xunit;

namespace Agent.Core.Tests.Llm;

public sealed class ChatOnlyTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 8, 9, 0, 0, TimeSpan.Zero);

    private static readonly ModelTool Tool = new("workspace_list", "List files", []);

    [Fact]
    public async Task APickedModelWithoutToolSupportAnswersWithoutToolsAndSaysSo()
    {
        var uncensored = new RecordingProvider("p2", "from uncensored");
        var router = new LlmRouter(
            [new ModelProfile("a", "p1", "a-model", true, 100_000, 1_000_000, true),
             new ModelProfile("b", "p2", "b-model", true, 100_000, 1_000_000, true)],
            [new RecordingProvider("p1", "from a"), uncensored],
            new InMemoryUsageLedger(),
            new FakeClock(Now),
            selection: new FixedSelection("b"),
            capabilities: new FixedCapabilities(supportsTools: false));

        var answer = await router.ChatAsync([new ChatTurn("user", "hi")], [Tool], CancellationToken.None);

        Assert.Equal("b", answer.ProfileId);
        Assert.True(answer.ChatOnly);
        Assert.Equal("from uncensored", answer.Text);
        Assert.Empty(uncensored.LastTools);
        Assert.Equal("system", uncensored.LastTurns[0].Role);
        Assert.Equal(LlmRouter.ChatOnlyNote, uncensored.LastTurns[0].Content);
    }

    [Fact]
    public async Task AutomaticRoutingStillSkipsModelsWithoutToolSupport()
    {
        var router = new LlmRouter(
            [new ModelProfile("a", "p1", "a-model", true, 100_000, 1_000_000, true),
             new ModelProfile("b", "p2", "b-model", false, 100_000, 1_000_000, true)],
            [new RecordingProvider("p1", "from a"), new RecordingProvider("p2", "from b")],
            new InMemoryUsageLedger(),
            new FakeClock(Now));

        var answer = await router.ChatAsync([new ChatTurn("user", "hi")], [Tool], CancellationToken.None);

        Assert.Equal("a", answer.ProfileId);
        Assert.False(answer.ChatOnly);
    }

    [Fact]
    public async Task APickedModelThatSupportsToolsKeepsThemAndIsNotChatOnly()
    {
        var provider = new RecordingProvider("p1", "from a");
        var router = new LlmRouter(
            [new ModelProfile("a", "p1", "a-model", true, 100_000, 1_000_000, true)],
            [provider],
            new InMemoryUsageLedger(),
            new FakeClock(Now),
            selection: new FixedSelection("a"),
            capabilities: new FixedCapabilities(supportsTools: true));

        var answer = await router.ChatAsync([new ChatTurn("user", "hi")], [Tool], CancellationToken.None);

        Assert.False(answer.ChatOnly);
        Assert.Single(provider.LastTools);
    }

    private sealed class RecordingProvider(string providerId, string text) : IModelProvider
    {
        public string ProviderId { get; } = providerId;

        public IReadOnlyList<ModelTool> LastTools { get; private set; } = [];

        public IReadOnlyList<ChatTurn> LastTurns { get; private set; } = [];

        public Task<ProviderReply> CompleteAsync(string model, string prompt, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderReply(text, 1, 1));

        public Task<ChatReply> ChatAsync(string model, IReadOnlyList<ChatTurn> turns, IReadOnlyList<ModelTool> tools, CancellationToken cancellationToken)
        {
            LastTurns = turns;
            LastTools = tools;
            return Task.FromResult(new ChatReply(text, [], 1, 1));
        }
    }

    private sealed class FixedSelection(string? profileId) : IModelSelection
    {
        public Task<string?> GetAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(profileId);

        public Task SetAsync(string? profileId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FixedCapabilities(bool supportsTools) : IModelCapabilities
    {
        public Task<bool?> SupportsToolsAsync(string providerId, string model, CancellationToken cancellationToken) =>
            Task.FromResult<bool?>(supportsTools);
    }
}
