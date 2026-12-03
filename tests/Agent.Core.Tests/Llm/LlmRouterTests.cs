using Agent.Core.Llm;
using Agent.Core.Tests.Fakes;
using Xunit;

namespace Agent.Core.Tests.Llm;

public sealed class LlmRouterTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = DateOnly.FromDateTime(Now.UtcDateTime);

    [Fact]
    public async Task FR42RateLimitedProfileFallsBackToTheNextProfile()
    {
        var first = new FakeProvider("p1", failWith: ProviderFailureKind.RateLimited);
        var second = new FakeProvider("p2", _ => new ProviderReply("from second", 3, 4));
        var router = Build(
            [Profile("a", "p1"), Profile("b", "p2")],
            [first, second]);

        var response = await router.CompleteAsync(new LlmRequest("hello"), CancellationToken.None);

        Assert.Equal("b", response.ProfileId);
        Assert.Equal("from second", response.Text);
        Assert.Equal(1, first.Calls);
        Assert.Equal(1, second.Calls);
    }

    [Fact]
    public async Task ThePickedModelIsTriedFirstAndTheOthersStayAsFallback()
    {
        var first = new FakeProvider("p1", _ => new ProviderReply("from first", 1, 1));
        var second = new FakeProvider("p2", _ => new ProviderReply("from second", 1, 1));
        var router = new LlmRouter(
            [Profile("a", "p1"), Profile("b", "p2")],
            [first, second],
            new InMemoryUsageLedger(),
            new FakeClock(Now),
            selection: new FixedSelection("b"));

        var response = await router.CompleteAsync(new LlmRequest("hello"), CancellationToken.None);

        Assert.Equal("b", response.ProfileId);
        Assert.Equal(0, first.Calls);
    }

    [Fact]
    public async Task ThePickedModelFallsBackWhenItFails()
    {
        var router = new LlmRouter(
            [Profile("a", "p1"), Profile("b", "p2")],
            [new FakeProvider("p1", _ => new ProviderReply("from first", 1, 1)),
             new FakeProvider("p2", failWith: ProviderFailureKind.Unavailable)],
            new InMemoryUsageLedger(),
            new FakeClock(Now),
            selection: new FixedSelection("b"));

        var response = await router.CompleteAsync(new LlmRequest("hello"), CancellationToken.None);

        Assert.Equal("a", response.ProfileId);
    }

    private sealed class FixedSelection(string? profileId) : IModelSelection
    {
        public Task<string?> GetAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(profileId);

        public Task SetAsync(string? profileId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task FR42UnavailableProviderAlsoFallsBack()
    {
        var router = Build(
            [Profile("a", "p1"), Profile("b", "p2")],
            [new FakeProvider("p1", failWith: ProviderFailureKind.Unavailable), new FakeProvider("p2")]);

        var response = await router.CompleteAsync(new LlmRequest("hello"), CancellationToken.None);

        Assert.Equal("b", response.ProfileId);
    }

    [Fact]
    public async Task FR44AnAnswerAfterAFallbackSaysWhichModelsFailedAndWhy()
    {
        var router = Build(
            [Profile("a", "p1"), Profile("notools", "p2", supportsTools: false), Profile("b", "p2")],
            [new FakeProvider("p1", failWith: ProviderFailureKind.Unavailable), new FakeProvider("p2")]);

        var answer = await router.ChatAsync([new ChatTurn("user", "hi")], [new ModelTool("lookup", "Look up.", ["key"])], CancellationToken.None);

        Assert.Equal("b", answer.ProfileId);
        Assert.Equal(["a:Unavailable", "notools:no-tools"], answer.Failures);
    }

    [Fact]
    public async Task FR42WhenEveryProfileFailsTheErrorCarriesKindsButNoProviderMessages()
    {
        var router = Build(
            [Profile("a", "p1"), Profile("b", "p2")],
            [new FakeProvider("p1", failWith: ProviderFailureKind.RateLimited),
             new FakeProvider("p2", failWith: ProviderFailureKind.Unavailable)]);

        var exception = await Assert.ThrowsAsync<LlmUnavailableException>(() =>
            router.CompleteAsync(new LlmRequest("hello"), CancellationToken.None));

        Assert.Contains("a:RateLimited", exception.Attempts);
        Assert.Contains("b:Unavailable", exception.Attempts);
        Assert.DoesNotContain(exception.Attempts, attempt => attempt.Contains("secret-detail", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FR43ProfileWithoutToolCallingIsSkippedWhenToolsAreNeeded()
    {
        var noTools = new FakeProvider("p1");
        var withTools = new FakeProvider("p2");
        var router = Build(
            [Profile("plain", "p1", supportsTools: false), Profile("tools", "p2", supportsTools: true)],
            [noTools, withTools]);

        var response = await router.CompleteAsync(new LlmRequest("call a tool", RequiresToolCalling: true), CancellationToken.None);

        Assert.Equal("tools", response.ProfileId);
        Assert.Equal(0, noTools.Calls);
    }

    [Fact]
    public async Task FR43ProfileWhoseContextIsTooSmallIsSkipped()
    {
        var small = new FakeProvider("p1");
        var large = new FakeProvider("p2");
        var router = Build(
            [Profile("small", "p1", contextTokens: 50), Profile("large", "p2", contextTokens: 10_000)],
            [small, large]);

        var longPrompt = new string('x', 400); // about 100 estimated tokens

        var response = await router.CompleteAsync(new LlmRequest(longPrompt), CancellationToken.None);

        Assert.Equal("large", response.ProfileId);
        Assert.Equal(0, small.Calls);
    }

    [Fact]
    public async Task FR43ALongAgentRunStillFitsByShorteningOldToolOutput()
    {
        var provider = new RecordingProvider("p1");
        var router = Build([Profile("small", "p1", contextTokens: 1_000)], [provider]);

        var answer = await router.ChatAsync(LongAgentRun(), [new ModelTool("lookup", "Look up.", ["key"])], CancellationToken.None);

        Assert.Equal("small", answer.ProfileId);
        var sent = Assert.Single(provider.Sent);
        Assert.Equal(LlmRouter.RemovedToolOutputNote, sent[3].Content);
        Assert.Equal("call-1", sent[3].ToolCallId);
        Assert.Equal(new string('n', 1_200), sent[^1].Content);
        Assert.Equal("read the files", sent[1].Content);
        Assert.True(answer.ContextTrimmed);
        Assert.Equal(1_000, answer.ContextTokens);
    }

    [Fact]
    public async Task FR43AnAnswerThatFitWithoutShorteningSaysSo()
    {
        var router = Build([Profile("big", "p1", contextTokens: 32_000)], [new RecordingProvider("p1")]);

        var answer = await router.ChatAsync([new ChatTurn("user", "hi")], [new ModelTool("lookup", "Look up.", ["key"])], CancellationToken.None);

        Assert.False(answer.ContextTrimmed);
        Assert.Equal(32_000, answer.ContextTokens);
    }

    [Fact]
    public void FR43ConversationThatFitsIsSentUnchanged()
    {
        var turns = new[] { new ChatTurn("user", "hi") };

        Assert.Same(turns, LlmRouter.FitToContext(turns, [], 1_000));
    }

    [Fact]
    public async Task FR43WhenNothingCanBeShortenedEnoughTheReasonIsRecorded()
    {
        var router = Build([Profile("tiny", "p1", contextTokens: 10)], [new FakeProvider("p1")]);

        var error = await Assert.ThrowsAsync<LlmUnavailableException>(() =>
            router.ChatAsync(LongAgentRun(), [], CancellationToken.None));

        Assert.Contains("tiny:context-too-long", error.Attempts);
    }

    [Fact]
    public async Task FR43TheWindowTheServerReportsWinsOverTheConfiguredSize()
    {
        var provider = new RecordingProvider("p1");
        var router = new LlmRouter(
            [Profile("local", "p1", contextTokens: 1_000)],
            [provider],
            new InMemoryUsageLedger(),
            new FakeClock(Now),
            capabilities: new FixedWindow(100_000));

        var answer = await router.ChatAsync(LongAgentRun(), [], CancellationToken.None);

        Assert.False(answer.ContextTrimmed);
        Assert.Equal(100_000, answer.ContextTokens);
        Assert.Equal(new string('o', 8_000), provider.Sent.Single()[3].Content);
    }

    [Fact]
    public async Task FR43PartOfAReportedWindowIsKeptForTheAnswer()
    {
        // About 2,300 estimated tokens fit a 3,000 window, but not once a quarter is kept for the answer.
        var router = new LlmRouter(
            [Profile("local", "p1", contextTokens: 100_000)],
            [new RecordingProvider("p1")],
            new InMemoryUsageLedger(),
            new FakeClock(Now),
            capabilities: new FixedWindow(3_000));

        var answer = await router.ChatAsync(LongAgentRun(), [], CancellationToken.None);

        Assert.True(answer.ContextTrimmed);
        Assert.Equal(3_000, answer.ContextTokens);
    }

    [Fact]
    public async Task FR43TheEstimateIsCorrectedByTheTokenCountsTheModelReports()
    {
        // The model reports far more prompt tokens than the estimate, as it does for code and paths.
        var provider = new RecordingProvider("p1", inputTokens: 3_000);
        var router = Build([Profile("local", "p1", contextTokens: 5_000)], [provider]);

        var first = await router.ChatAsync([new ChatTurn("user", "hi")], [], CancellationToken.None);
        var second = await router.ChatAsync(LongAgentRun(), [], CancellationToken.None);

        // Uncorrected, about 2,300 estimated tokens would fit 5,000. Corrected by the reported counts, they do not.
        Assert.False(first.ContextTrimmed);
        Assert.True(second.ContextTrimmed);
        Assert.Equal(LlmRouter.RemovedToolOutputNote, provider.Sent[1][3].Content);
    }

    [Fact]
    public async Task FR43AnAnswerThatTookASecondCallReportsThePromptOfTheCallThatAnswered()
    {
        var provider = new RecordingProvider("p1", inputTokens: 900, contextInputTokens: 500);
        var router = Build([Profile("local", "p1")], [provider]);

        var answer = await router.ChatAsync([new ChatTurn("user", "hi")], [], CancellationToken.None);

        Assert.Equal(900, answer.InputTokens);
        Assert.Equal(500, answer.ContextUsed);
    }

    private sealed class FixedWindow(int tokens) : IModelCapabilities
    {
        public Task<bool?> SupportsToolsAsync(string providerId, string model, CancellationToken cancellationToken) =>
            Task.FromResult<bool?>(true);

        public Task<int?> ContextWindowAsync(string providerId, string model, CancellationToken cancellationToken) =>
            Task.FromResult<int?>(tokens);
    }

    /// <summary>System, user, then two rounds of tool calls: an old 8,000-character result and a new 1,200-character one.</summary>
    private static List<ChatTurn> LongAgentRun() =>
    [
        new("system", "You are an assistant."),
        new("user", "read the files"),
        new("assistant", null, [new ModelToolCall("call-1", "lookup", new Dictionary<string, string> { ["key"] = "old" })]),
        new("tool", new string('o', 8_000), ToolCallId: "call-1"),
        new("assistant", null, [new ModelToolCall("call-2", "lookup", new Dictionary<string, string> { ["key"] = "new" })]),
        new("tool", new string('n', 1_200), ToolCallId: "call-2"),
    ];

    private sealed class RecordingProvider(string providerId, long inputTokens = 1, long? contextInputTokens = null) : IModelProvider
    {
        public string ProviderId { get; } = providerId;

        public List<IReadOnlyList<ChatTurn>> Sent { get; } = [];

        public Task<ProviderReply> CompleteAsync(string model, string prompt, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderReply("answer", 1, 1));

        public Task<ChatReply> ChatAsync(string model, IReadOnlyList<ChatTurn> turns, IReadOnlyList<ModelTool> tools, CancellationToken cancellationToken)
        {
            Sent.Add(turns);
            return Task.FromResult(new ChatReply("done", [], inputTokens, 1, ContextInputTokens: contextInputTokens));
        }
    }

    [Fact]
    public async Task NFR9ProfileThatSpentItsDailyBudgetIsSkipped()
    {
        var ledger = new InMemoryUsageLedger();
        await ledger.AddAsync("a", Today, 100, CancellationToken.None);
        var first = new FakeProvider("p1");
        var second = new FakeProvider("p2");
        var router = Build(
            [Profile("a", "p1", dailyBudget: 100), Profile("b", "p2", dailyBudget: 1000)],
            [first, second],
            ledger);

        var response = await router.CompleteAsync(new LlmRequest("hello"), CancellationToken.None);

        Assert.Equal("b", response.ProfileId);
        Assert.Equal(0, first.Calls);
    }

    [Fact]
    public async Task NFR9SuccessfulCallIsRecordedAgainstTheProfileForToday()
    {
        var ledger = new InMemoryUsageLedger();
        var router = Build([Profile("a", "p1", dailyBudget: 1000)], [new FakeProvider("p1")], ledger);

        await router.CompleteAsync(new LlmRequest("hello"), CancellationToken.None);

        Assert.Equal(15, ledger.Total("a", Today)); // 10 input + 5 output from the fake provider
    }

    [Fact]
    public async Task FR44OfflineLastResortAnswersWhenHostedProfilesFail()
    {
        var router = Build(
            [Profile("a", "p1"), Profile("offline", "offline")],
            [new FakeProvider("p1", failWith: ProviderFailureKind.RateLimited),
             new FakeProvider("offline", _ => new ProviderReply("offline answer", 0, 0))]);

        var response = await router.CompleteAsync(new LlmRequest("hello"), CancellationToken.None);

        Assert.Equal("offline", response.ProfileId);
        Assert.Equal("offline answer", response.Text);
    }

    [Fact]
    public async Task FR41DisabledProfileIsNeverCalled()
    {
        var disabled = new FakeProvider("p1");
        var router = Build(
            [Profile("a", "p1", enabled: false), Profile("b", "p2")],
            [disabled, new FakeProvider("p2")]);

        var response = await router.CompleteAsync(new LlmRequest("hello"), CancellationToken.None);

        Assert.Equal("b", response.ProfileId);
        Assert.Equal(0, disabled.Calls);
    }

    private static ModelProfile Profile(
        string id,
        string providerId,
        bool supportsTools = true,
        int contextTokens = 100_000,
        long dailyBudget = 1_000_000,
        bool enabled = true,
        int maxAttempts = 1) =>
        new(id, providerId, $"{id}-model", supportsTools, contextTokens, dailyBudget, enabled, maxAttempts);

    private static LlmRouter Build(
        IReadOnlyList<ModelProfile> profiles,
        IReadOnlyList<IModelProvider> providers,
        InMemoryUsageLedger? ledger = null) =>
        new(profiles, providers, ledger ?? new InMemoryUsageLedger(), new FakeClock(Now));

    [Fact]
    public async Task FR42TransientFailureIsRetriedOnTheSameProfile()
    {
        var provider = new FlakyProvider("p1", failures: 1, ProviderFailureKind.RateLimited);
        var router = new LlmRouter([Profile("a", "p1", maxAttempts: 3)], [provider], new InMemoryUsageLedger(), new FakeClock(Now), retryDelay: TimeSpan.Zero);

        var response = await router.CompleteAsync(new LlmRequest("hello"), CancellationToken.None);

        Assert.Equal("a", response.ProfileId);
        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task FR42RejectedRequestIsNotRetried()
    {
        var provider = new FakeProvider("p1", failWith: ProviderFailureKind.Rejected);
        var second = new FakeProvider("p2");
        var router = new LlmRouter(
            [Profile("a", "p1", maxAttempts: 3), Profile("b", "p2")],
            [provider, second],
            new InMemoryUsageLedger(),
            new FakeClock(Now),
            retryDelay: TimeSpan.Zero);

        var response = await router.CompleteAsync(new LlmRequest("hello"), CancellationToken.None);

        Assert.Equal("b", response.ProfileId);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task NFR9QuotaAlertFiresOnceWhenAProfileReachesEightyPercentOfItsBudget()
    {
        var ledger = new InMemoryUsageLedger();
        await ledger.AddAsync("a", Today, 70, CancellationToken.None);
        var alerts = new RecordingAlerts();
        var router = new LlmRouter(
            [Profile("a", "p1", dailyBudget: 100)],
            [new FakeProvider("p1")],
            ledger,
            new FakeClock(Now),
            alerts,
            retryDelay: TimeSpan.Zero);

        await router.CompleteAsync(new LlmRequest("hello"), CancellationToken.None);
        await router.CompleteAsync(new LlmRequest("hello"), CancellationToken.None);

        var alert = Assert.Single(alerts.Raised);
        Assert.Equal("a", alert.ProfileId);
        Assert.Equal(85, alert.Used);
        Assert.Equal(100, alert.Budget);
    }

    [Fact]
    public async Task NFR9AnUnlimitedBudgetNeverAlerts()
    {
        var ledger = new InMemoryUsageLedger();
        await ledger.AddAsync("a", Today, 5_000_000_000, CancellationToken.None);
        var alerts = new RecordingAlerts();
        var router = new LlmRouter(
            [Profile("a", "p1", dailyBudget: long.MaxValue)],
            [new FakeProvider("p1")],
            ledger,
            new FakeClock(Now),
            alerts,
            retryDelay: TimeSpan.Zero);

        var response = await router.CompleteAsync(new LlmRequest("hello"), CancellationToken.None);

        Assert.Equal("a", response.ProfileId);
        Assert.Empty(alerts.Raised);
    }

    private sealed class FlakyProvider(string providerId, int failures, ProviderFailureKind kind) : IModelProvider
    {
        private int remaining = failures;

        public string ProviderId { get; } = providerId;

        public int Calls { get; private set; }

        public Task<ProviderReply> CompleteAsync(string model, string prompt, CancellationToken cancellationToken)
        {
            Calls++;
            if (remaining-- > 0)
            {
                throw new ProviderException(kind, "transient");
            }

            return Task.FromResult(new ProviderReply("ok", 10, 5));
        }
    }

    private sealed class RecordingAlerts : IQuotaAlerts
    {
        public List<(string ProfileId, long Used, long Budget)> Raised { get; } = [];

        public Task RaiseAsync(string profileId, long usedTokens, long budgetTokens, CancellationToken cancellationToken)
        {
            Raised.Add((profileId, usedTokens, budgetTokens));
            return Task.CompletedTask;
        }
    }
}
