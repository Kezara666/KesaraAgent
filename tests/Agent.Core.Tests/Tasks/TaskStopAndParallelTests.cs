using Agent.Core.Agent;
using Agent.Core.Llm;
using Agent.Core.Ports;
using Agent.Core.Tasks;
using Agent.Core.Tests.Fakes;
using Agent.Core.Workflows;
using Xunit;

namespace Agent.Core.Tests.Tasks;

public sealed class TaskStopAndParallelTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 2, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task FR85StopEndsARunningTaskAsCancelledAndStopsTheModelCall()
    {
        var store = new InMemoryTaskStore();
        var clock = new FakeClock(Start);
        var cancellations = new TaskCancellations();
        var service = new TaskService(store, new InMemoryTaskDispatcher(), clock, cancellations);
        var model = new BlockingModel();
        var processor = Processor(store, model, clock, cancellations);
        var submitted = await service.SubmitAsync("long job", idempotencyKey: null, CancellationToken.None);

        var run = processor.ProcessAsync(submitted.Task.Id, CancellationToken.None);
        await model.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = await service.CancelAsync(submitted.Task.Id, CancellationToken.None);
        await run.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(CancelOutcome.Stopping, stop.Outcome);
        var stopped = await service.GetAsync(submitted.Task.Id, CancellationToken.None);
        Assert.Equal(AgentTaskStatus.Cancelled, stopped!.Status);
        Assert.Equal(TaskProcessor.StoppedText, stopped.Result);
    }

    [Fact]
    public async Task FR85AQueuedTaskThatIsStoppedNeverRuns()
    {
        var store = new InMemoryTaskStore();
        var clock = new FakeClock(Start);
        var cancellations = new TaskCancellations();
        var service = new TaskService(store, new InMemoryTaskDispatcher(), clock, cancellations);
        var calls = 0;
        var processor = Processor(store, new ScriptedLlmClient(_ => { calls++; return "ok"; }), clock, cancellations);
        var submitted = await service.SubmitAsync("hi", idempotencyKey: null, CancellationToken.None);

        var stop = await service.CancelAsync(submitted.Task.Id, CancellationToken.None);
        await processor.ProcessAsync(submitted.Task.Id, CancellationToken.None);

        Assert.Equal(CancelOutcome.Cancelled, stop.Outcome);
        Assert.Equal(0, calls);
        Assert.Equal(AgentTaskStatus.Cancelled, (await service.GetAsync(submitted.Task.Id, CancellationToken.None))!.Status);
    }

    [Fact]
    public async Task FR85StoppingAFinishedOrMissingTaskChangesNothing()
    {
        var store = new InMemoryTaskStore();
        var clock = new FakeClock(Start);
        var service = new TaskService(store, new InMemoryTaskDispatcher(), clock, new TaskCancellations());
        var processor = Processor(store, new ScriptedLlmClient(_ => "done"), clock, null);
        var submitted = await service.SubmitAsync("hi", idempotencyKey: null, CancellationToken.None);
        await processor.ProcessAsync(submitted.Task.Id, CancellationToken.None);

        Assert.Equal(CancelOutcome.AlreadyFinished, (await service.CancelAsync(submitted.Task.Id, CancellationToken.None)).Outcome);
        Assert.Equal(CancelOutcome.NotFound, (await service.CancelAsync(Guid.NewGuid(), CancellationToken.None)).Outcome);
        Assert.Equal(AgentTaskStatus.Done, (await service.GetAsync(submitted.Task.Id, CancellationToken.None))!.Status);
    }

    [Fact]
    public async Task FR44WhenNoModelAnswersTheTaskSaysWhyEachOneFailed()
    {
        var store = new InMemoryTaskStore();
        var clock = new FakeClock(Start);
        var service = new TaskService(store, new InMemoryTaskDispatcher(), clock);
        var model = new OfflineModel(["ollama-main:Unavailable", "openrouter-main:budget-exhausted"]);
        var processor = Processor(store, model, clock, null);
        var submitted = await service.SubmitAsync("try again", idempotencyKey: null, CancellationToken.None);

        await processor.ProcessAsync(submitted.Task.Id, CancellationToken.None);

        var failed = await service.GetAsync(submitted.Task.Id, CancellationToken.None);
        Assert.Equal(AgentTaskStatus.Failed, failed!.Status);
        Assert.Contains("What happened:", failed.Result, StringComparison.Ordinal);
        Assert.Contains("- ollama-main did not answer", failed.Result, StringComparison.Ordinal);
        Assert.Contains("- openrouter-main has used its daily token budget", failed.Result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR85TasksOfDifferentChatsRunSideBySide()
    {
        using var gate = new TaskRunGate(maxParallel: 2);
        var firstStarted = new TaskCompletionSource();
        var release = new TaskCompletionSource();

        var first = gate.RunAsync(Guid.NewGuid(), async () => { firstStarted.SetResult(); await release.Task; }, CancellationToken.None);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondRan = false;
        await gate.RunAsync(Guid.NewGuid(), () => { secondRan = true; return Task.CompletedTask; }, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        release.SetResult();
        await first;

        Assert.True(secondRan);
    }

    [Fact]
    public async Task FR85TasksOfOneChatRunOneAfterAnother()
    {
        using var gate = new TaskRunGate(maxParallel: 4);
        var chat = Guid.NewGuid();
        var firstStarted = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var order = new List<string>();

        var first = gate.RunAsync(chat, async () => { firstStarted.SetResult(); await release.Task; order.Add("first"); }, CancellationToken.None);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = gate.RunAsync(chat, () => { order.Add("second"); return Task.CompletedTask; }, CancellationToken.None);
        await Task.Delay(50);
        Assert.Empty(order);

        release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["first", "second"], order);
    }

    [Theory]
    [InlineData("nim|vendor/model:RateLimited", "nim|vendor/model is rate limited")]
    [InlineData("ollama|hf.co/x:Q8_0:Rejected", "ollama|hf.co/x:Q8_0 refused the request")]
    [InlineData("big:context-too-long", "big cannot fit this conversation")]
    [InlineData("plain:no-tools", "plain does not support tool calls")]
    public void FR44FailureCodesBecomeSentences(string code, string expectedStart)
    {
        Assert.StartsWith(expectedStart, ModelFailureText.Describe(code), StringComparison.Ordinal);
    }

    private static TaskProcessor Processor(ITaskStore store, ILlmClient llm, TimeProvider clock, TaskCancellations? cancellations)
    {
        var tools = new ToolRegistry([]);
        var loop = new AgentLoop(llm, tools, tools, tools, new InMemoryApprovalStore(), new InMemoryAuditLog(), clock);
        return new TaskProcessor(store, loop, clock, cancellations);
    }

    private sealed class BlockingModel : ILlmClient
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public async Task<ModelAnswer> ChatAsync(IReadOnlyList<ChatTurn> turns, IReadOnlyList<ModelTool> tools, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("Not reached.");
        }
    }

    private sealed class OfflineModel(IReadOnlyList<string> failures) : ILlmClient
    {
        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ModelAnswer> ChatAsync(IReadOnlyList<ChatTurn> turns, IReadOnlyList<ModelTool> tools, CancellationToken cancellationToken) =>
            Task.FromResult(new ModelAnswer("[offline] No model could answer.", [], 0, 0, LlmRouter.OfflineProfileId, Failures: failures));
    }
}
