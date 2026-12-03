using Agent.Core.Llm;
using Agent.Core.Tests.Fakes;
using Xunit;

namespace Agent.Core.Tests.Llm;

public sealed class ModelCatalogTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 8, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AKeyRoundTripsProviderAndModelEvenWhenTheModelHasColonsAndSlashes()
    {
        var key = ModelKey.For("openrouter", "vendor/model:free");

        Assert.True(ModelKey.TryParse(key, out var provider, out var model));
        Assert.Equal("openrouter", provider);
        Assert.Equal("vendor/model:free", model);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no-bar")]
    [InlineData("|model")]
    [InlineData("provider|")]
    public void MalformedKeysAreRejected(string key)
    {
        Assert.False(ModelKey.TryParse(key, out _, out _));
    }

    [Fact]
    public async Task APickedDiscoveredModelIsRoutedThroughItsProvider()
    {
        var provider = new FakeProvider("p1", _ => new ProviderReply("from discovered", 1, 1));
        var router = new LlmRouter(
            [new ModelProfile("a", "p1", "a-model", true, 100_000, 1_000_000, true)],
            [provider],
            new InMemoryUsageLedger(),
            new FakeClock(Now),
            selection: new FixedSelection(ModelKey.For("p1", "vendor/other-model")));

        var response = await router.CompleteAsync(new LlmRequest("hello"), CancellationToken.None);

        Assert.Equal("from discovered", response.Text);
        Assert.Equal(ModelKey.For("p1", "vendor/other-model"), response.ProfileId);
        Assert.Equal("vendor/other-model", response.Model);
    }

    [Fact]
    public async Task APickForAnUnconfiguredProviderFallsBackToTheConfiguredOrder()
    {
        var provider = new FakeProvider("p1", _ => new ProviderReply("from configured", 1, 1));
        var router = new LlmRouter(
            [new ModelProfile("a", "p1", "a-model", true, 100_000, 1_000_000, true)],
            [provider],
            new InMemoryUsageLedger(),
            new FakeClock(Now),
            selection: new FixedSelection(ModelKey.For("missing-provider", "x")));

        var response = await router.CompleteAsync(new LlmRequest("hello"), CancellationToken.None);

        Assert.Equal("a", response.ProfileId);
    }

    [Fact]
    public async Task FR42APickedModelFromAKeylessProviderHasNoDailyBudget()
    {
        var key = ModelKey.For("local", "small-model");
        var ledger = new InMemoryUsageLedger();
        await ledger.AddAsync(key, DateOnly.FromDateTime(Now.UtcDateTime), ModelKey.DiscoveredDailyTokenBudget * 3, CancellationToken.None);
        var router = new LlmRouter(
            [new ModelProfile("hosted", "p2", "hosted-model", true, 100_000, 1_000_000, true)],
            [new FakeProvider("local", _ => new ProviderReply("from local", 1, 1)), new FakeProvider("p2", _ => new ProviderReply("from hosted", 1, 1))],
            ledger,
            new FakeClock(Now),
            selection: new FixedSelection(key),
            unmeteredProviders: new HashSet<string>(StringComparer.Ordinal) { "local" });

        var response = await router.CompleteAsync(new LlmRequest("hello"), CancellationToken.None);

        Assert.Equal(key, response.ProfileId);
        Assert.Equal("from local", response.Text);
    }

    [Fact]
    public async Task FR42APickedModelFromAKeyedProviderStopsAtItsDailyBudget()
    {
        var key = ModelKey.For("p1", "paid-model");
        var ledger = new InMemoryUsageLedger();
        await ledger.AddAsync(key, DateOnly.FromDateTime(Now.UtcDateTime), ModelKey.DiscoveredDailyTokenBudget, CancellationToken.None);
        var router = new LlmRouter(
            [new ModelProfile("hosted", "p2", "hosted-model", true, 100_000, 1_000_000, true)],
            [new FakeProvider("p1"), new FakeProvider("p2", _ => new ProviderReply("from hosted", 1, 1))],
            ledger,
            new FakeClock(Now),
            selection: new FixedSelection(key));

        var response = await router.CompleteAsync(new LlmRequest("hello"), CancellationToken.None);

        Assert.Equal("hosted", response.ProfileId);
    }

    [Fact]
    public async Task FR43APickedModelGetsTheWindowConfiguredForItsProvider()
    {
        var router = new LlmRouter(
            [new ModelProfile("nim-main", "nim", "listed-model", true, 128_000, 1_000_000, true)],
            [new FakeProvider("nim", _ => new ProviderReply("ok", 1, 1))],
            new InMemoryUsageLedger(),
            new FakeClock(Now),
            selection: new FixedSelection(ModelKey.For("nim", "vendor/picked-model")));

        var answer = await router.ChatAsync([new ChatTurn("user", "hi")], [], CancellationToken.None);

        Assert.Equal(128_000, answer.ContextTokens);
    }

    [Fact]
    public void FR43AProviderWithoutAConfiguredProfileKeepsTheDefaultWindow()
    {
        IReadOnlyList<ModelProfile> profiles = [new ModelProfile("nim-main", "nim", "m", true, 128_000, 1_000_000, true)];

        Assert.Equal(128_000, ModelKey.ContextFor("nim", profiles));
        Assert.Equal(ModelKey.DiscoveredContextTokens, ModelKey.ContextFor("other", profiles));
    }

    private sealed class FixedSelection(string? profileId) : IModelSelection
    {
        public Task<string?> GetAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(profileId);

        public Task SetAsync(string? profileId, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
