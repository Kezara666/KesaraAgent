using Agent.Core.Llm;
using Agent.Core.Tests.Fakes;
using Xunit;

namespace Agent.Core.Tests.Llm;

public sealed class AnsweredByTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 8, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AnAnswerReportsTheModelThatWroteIt()
    {
        var router = new LlmRouter(
            [new ModelProfile("a", "p1", "a-model", true, 100_000, 1_000_000, true)],
            [new FakeProvider("p1", _ => new ProviderReply("hi", 1, 1))],
            new InMemoryUsageLedger(),
            new FakeClock(Now));

        var answer = await router.ChatAsync([new ChatTurn("user", "hi")], [], CancellationToken.None);

        Assert.Equal("a", answer.ProfileId);
        Assert.Null(answer.RequestedProfileId);
    }

    [Fact]
    public async Task AFallbackKeepsTheRequestedModelSoTheUiCanShowTheDifference()
    {
        var router = new LlmRouter(
            [new ModelProfile("a", "p1", "a-model", true, 100_000, 1_000_000, true),
             new ModelProfile("b", "p2", "b-model", true, 100_000, 1_000_000, true)],
            [new FakeProvider("p1", _ => new ProviderReply("from a", 1, 1)),
             new FakeProvider("p2", failWith: ProviderFailureKind.Rejected)],
            new InMemoryUsageLedger(),
            new FakeClock(Now),
            selection: new FixedSelection("b"));

        var answer = await router.ChatAsync([new ChatTurn("user", "hi")], [], CancellationToken.None);

        Assert.Equal("a", answer.ProfileId);
        Assert.Equal("b", answer.RequestedProfileId);
    }

    private sealed class FixedSelection(string? profileId) : IModelSelection
    {
        public Task<string?> GetAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(profileId);

        public Task SetAsync(string? profileId, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
