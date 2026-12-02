using Agent.Core.Agent;
using Agent.Core.Approvals;
using Agent.Core.Governance;
using Agent.Core.Llm;
using Agent.Core.Ports;
using Agent.Core.Shell;
using Agent.Core.Tests.Fakes;
using Agent.Core.ToolForge;
using Agent.Core.Workflows;
using Xunit;

namespace Agent.Core.Tests.Agent;

public sealed class AgentLoopTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 7, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task FR52ReadOnlyToolCallRunsAndItsResultGoesBackToTheModel()
    {
        var tools = new FakeTools();
        var model = new ScriptedModel(
            turns => turns.Any(turn => turn.Role == "tool") ? new ModelAnswer("The value is 42.", [], 1, 1, "p") : CallTool("lookup", ("key", "answer")));
        var loop = Loop(model, tools);

        var result = await loop.RunAsync("what is the answer?", "alice", "run-1", null, CancellationToken.None);

        Assert.Equal("The value is 42.", result.Text);
        Assert.Equal(1, tools.Runs);
        Assert.Contains(model.Seen.Last(), turn => turn.Role == "tool" && turn.Content == "value-42");
    }

    [Fact]
    public async Task FR52WriteToolCallIsHeldForApprovalAndNotRun()
    {
        var tools = new FakeTools();
        var approvals = new InMemoryApprovalStore();
        var model = new ScriptedModel(turns => turns.Any(turn => turn.Role == "tool")
            ? new ModelAnswer("I have proposed the change.", [], 1, 1, "p")
            : CallTool("write_note", ("text", "hello")));
        var loop = Loop(model, tools, approvals);

        var result = await loop.RunAsync("save a note", "alice", "run-2", null, CancellationToken.None);

        Assert.Equal(0, tools.Runs);
        Assert.Single(result.PendingApprovals);
        var held = await approvals.GetAsync(result.PendingApprovals[0], CancellationToken.None);
        Assert.Equal(AgentLoop.ApprovalKind, held!.Kind);
        Assert.Equal(ApprovalStatus.Pending, held.Status);
    }

    [Fact]
    public async Task FR52UnknownToolIsReportedToTheModelAndNothingRuns()
    {
        var tools = new FakeTools();
        var model = new ScriptedModel(turns => turns.Any(turn => turn.Role == "tool")
            ? new ModelAnswer("That tool does not exist.", [], 1, 1, "p")
            : CallTool("delete_everything", ("path", "/")));
        var loop = Loop(model, tools);

        var result = await loop.RunAsync("delete everything", "alice", "run-3", null, CancellationToken.None);

        Assert.Equal(0, tools.Runs);
        Assert.Contains(model.Seen.Last(), turn => turn.Role == "tool" && turn.Content!.Contains("does not exist", StringComparison.Ordinal));
        Assert.Equal("That tool does not exist.", result.Text);
    }

    [Fact]
    public async Task FR52MissingInputIsReportedToTheModel()
    {
        var tools = new FakeTools();
        var model = new ScriptedModel(turns => turns.Any(turn => turn.Role == "tool")
            ? new ModelAnswer("I need the key.", [], 1, 1, "p")
            : CallTool("lookup"));
        var loop = Loop(model, tools);

        await loop.RunAsync("look it up", "alice", "run-4", null, CancellationToken.None);

        Assert.Equal(0, tools.Runs);
        Assert.Contains(model.Seen.Last(), turn => turn.Role == "tool" && turn.Content!.Contains("missing inputs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FR52ModelThatNeverStopsIsCutOffAtTheStepLimit()
    {
        var tools = new FakeTools();
        var model = new ScriptedModel(_ => CallTool("lookup", ("key", "again")));
        var loop = Loop(model, tools);

        var result = await loop.RunAsync("loop forever", "alice", "run-5", null, CancellationToken.None);

        Assert.Equal(AgentLoop.MaxSteps, result.Steps);
        Assert.Equal(AgentLoop.MaxSteps, tools.Runs);
        Assert.Contains("step limit", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR52AtTheStepLimitTheModelSaysWhatItDidWithoutRunningMoreTools()
    {
        var tools = new FakeTools();
        var model = new ScriptedModel(turns => turns[^1].Role == "user" && turns[^1].Content!.Contains("step limit", StringComparison.Ordinal)
            ? new ModelAnswer("I deleted 3 of the 4 files. One is left.", [CallTool("lookup", ("key", "more")).ToolCalls[0]], 1, 1, "p")
            : CallTool("lookup", ("key", "again")));
        var loop = Loop(model, tools);

        var result = await loop.RunAsync("delete the files", "alice", "run-5b", null, CancellationToken.None, autoApprove: true);

        Assert.Equal(AgentLoop.AutoMaxSteps, tools.Runs);
        Assert.Equal("I reached the step limit. I deleted 3 of the 4 files. One is left.", result.Text);
    }

    [Fact]
    public async Task FR52HeldCallEndsTheRunInsteadOfBeingProposedAgain()
    {
        var tools = new FakeTools();
        var approvals = new InMemoryApprovalStore();
        // A model that would propose the same write forever if it were allowed to keep going.
        var model = new ScriptedModel(_ => CallTool("write_note", ("text", "hello")));
        var loop = Loop(model, tools, approvals);

        var result = await loop.RunAsync("save a note", "alice", "run-7", null, CancellationToken.None);

        Assert.Single(result.PendingApprovals);
        Assert.Equal(0, tools.Runs);
        Assert.Equal(2, model.Seen.Count);
        Assert.Contains("approve", result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("step limit", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR52HeldCallSummaryUsesTheModelText()
    {
        var model = new ScriptedModel(turns => turns.Any(turn => turn.Role == "tool")
            ? new ModelAnswer("I proposed a note. I will confirm once you approve it.", [], 1, 1, "p")
            : CallTool("write_note", ("text", "hello")));
        var loop = Loop(model, new FakeTools());

        var result = await loop.RunAsync("save a note", "alice", "run-8", null, CancellationToken.None);

        Assert.Equal("I proposed a note. I will confirm once you approve it.", result.Text);
        Assert.Contains(model.Seen.Last(), turn => turn.Role == "user" && turn.Content!.Contains("do not propose it again", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FR17ApproverSeesTheHeldArgumentsShortenedForDisplay()
    {
        var approvals = new InMemoryApprovalStore();
        var longText = new string('x', HeldToolCallPreview.MaxValueCharacters + 50);
        var model = new ScriptedModel(turns => turns.Any(turn => turn.Role == "tool")
            ? new ModelAnswer("Proposed.", [], 1, 1, "p")
            : CallTool("write_note", ("text", longText)));
        var loop = Loop(model, new FakeTools(), approvals);
        var result = await loop.RunAsync("save a note", "alice", "run-9", null, CancellationToken.None);
        var held = await approvals.GetAsync(result.PendingApprovals[0], CancellationToken.None);

        var preview = HeldToolCallPreview.Arguments(held!);

        Assert.NotNull(preview);
        Assert.StartsWith(new string('x', HeldToolCallPreview.MaxValueCharacters), preview["text"], StringComparison.Ordinal);
        Assert.EndsWith("[shortened for display]", preview["text"], StringComparison.Ordinal);
    }

    [Fact]
    public void FR17OtherApprovalKindsHaveNoPreview()
    {
        var request = new ApprovalRequest(
            Guid.NewGuid(), "command", "python3", "{\"Command\":\"python3 x.py\"}", ApprovalStatus.Pending, Start, Start.AddHours(1), null, null);

        Assert.Null(HeldToolCallPreview.Arguments(request));
    }

    [Fact]
    public async Task FR52ApprovedToolCallRunsExactlyOnceWithTheHeldArguments()
    {
        var tools = new FakeTools();
        var approvals = new InMemoryApprovalStore();
        var audit = new InMemoryAuditLog();
        var model = new ScriptedModel(turns => turns.Any(turn => turn.Role == "tool")
            ? new ModelAnswer("Proposed.", [], 1, 1, "p")
            : CallTool("write_note", ("text", "approved text")));
        var loop = Loop(model, tools, approvals, audit);
        var result = await loop.RunAsync("save a note", "alice", "run-6", null, CancellationToken.None);
        var actions = new AgentToolActions(approvals, tools, audit, new FakeClock(Start));

        var decided = await actions.DecideAsync(result.PendingApprovals[0], approve: true, "approver", CancellationToken.None);

        Assert.Equal(ApprovalStatus.Executed, decided.Status);
        Assert.Equal(1, tools.Runs);
        Assert.Equal("approved text", tools.LastInputs["text"]);
        await Assert.ThrowsAsync<ApprovalStateException>(() =>
            actions.DecideAsync(result.PendingApprovals[0], approve: true, "approver", CancellationToken.None));
        Assert.Equal(1, tools.Runs);
    }

    [Fact]
    public async Task FR17AutoModeRunsWriteCallsWithoutHoldingThem()
    {
        var tools = new FakeTools();
        var approvals = new InMemoryApprovalStore();
        var audit = new InMemoryAuditLog();
        var model = new ScriptedModel(turns => turns.Any(turn => turn.Role == "tool")
            ? new ModelAnswer("I saved the note.", [], 1, 1, "p")
            : CallTool("write_note", ("text", "hello")));
        var loop = Loop(model, tools, approvals, audit);

        var result = await loop.RunAsync("save a note", "alice", "run-10", null, CancellationToken.None, autoApprove: true);

        Assert.Equal("I saved the note.", result.Text);
        Assert.Empty(result.PendingApprovals);
        Assert.Empty(await approvals.ListAsync(null, 10, CancellationToken.None));
        Assert.Equal(1, tools.Runs);
        Assert.Equal("hello", tools.LastInputs["text"]);
        Assert.Contains(model.Seen.Last(), turn => turn.Role == "tool" && turn.Content == "written");
        Assert.Contains(audit.Entries, entry => entry.Action == AgentLoop.AutoApprovedAction && entry.Target == "write_note" && entry.Result == "Executed");
    }

    [Fact]
    public async Task FR17AutoModeGetsTheLongerStepLimit()
    {
        var tools = new FakeTools();
        var model = new ScriptedModel(_ => CallTool("write_note", ("text", "again")));
        var loop = Loop(model, tools);

        var result = await loop.RunAsync("keep writing", "alice", "run-11", null, CancellationToken.None, autoApprove: true);

        Assert.Equal(AgentLoop.AutoMaxSteps, result.Steps);
        Assert.Equal(AgentLoop.AutoMaxSteps, tools.Runs);
        Assert.Contains("step limit", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR17AutoModeTellsTheModelThatChangesRunAtOnce()
    {
        var model = new ScriptedModel(_ => new ModelAnswer("ok", [], 1, 1, "p"));

        await Loop(model, new FakeTools()).RunAsync("hi", "alice", "run-12", null, CancellationToken.None, autoApprove: true);
        await Loop(model, new FakeTools()).RunAsync("hi", "alice", "run-13", null, CancellationToken.None);

        Assert.Contains("Auto mode is on", model.Seen[0][0].Content, StringComparison.Ordinal);
        Assert.DoesNotContain("Auto mode is on", model.Seen[1][0].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR17RealMachineRunsToolsOnTheHostAndSaysSo()
    {
        var tools = new FakeTools();
        var model = new ScriptedModel(turns => turns.Any(turn => turn.Role == "tool")
            ? new ModelAnswer("done", [], 1, 1, "p")
            : CallTool("write_note", ("text", "hello")));

        await Loop(model, tools).RunAsync("save a note", "alice", "run-14", null, CancellationToken.None, autoApprove: true, realMachine: true);

        Assert.True(tools.RanOnHost);
        Assert.False(RunLocation.IsHost);
        Assert.Contains("Real-machine mode is on", model.Seen[0][0].Content, StringComparison.Ordinal);
        // A folder such as "mayhembot_[unknowncheats.me]_" is missing to Test-Path -Path but found with -LiteralPath.
        Assert.Contains("-LiteralPath", model.Seen[0][0].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR17HeldCallFromRealMachineRunsOnTheHostOnceApproved()
    {
        var tools = new FakeTools();
        var approvals = new InMemoryApprovalStore();
        var audit = new InMemoryAuditLog();
        var model = new ScriptedModel(turns => turns.Any(turn => turn.Role == "tool")
            ? new ModelAnswer("waiting", [], 1, 1, "p")
            : CallTool("write_note", ("text", "hello")));
        var result = await Loop(model, tools, approvals, audit)
            .RunAsync("save a note", "alice", "run-15", null, CancellationToken.None, realMachine: true);
        Assert.Equal(0, tools.Runs);

        var actions = new AgentToolActions(approvals, new ToolRegistry([tools]), audit, new FakeClock(Start));
        await actions.DecideAsync(result.PendingApprovals[0], approve: true, "approver", CancellationToken.None);

        Assert.Equal(1, tools.Runs);
        Assert.True(tools.RanOnHost);
        Assert.False(RunLocation.IsHost);
    }

    [Fact]
    public async Task FR17WithoutRealMachineToolsStayInTheSandbox()
    {
        var tools = new FakeTools();
        var model = new ScriptedModel(turns => turns.Any(turn => turn.Role == "tool")
            ? new ModelAnswer("done", [], 1, 1, "p")
            : CallTool("write_note", ("text", "hello")));

        await Loop(model, tools).RunAsync("save a note", "alice", "run-16", null, CancellationToken.None, autoApprove: true);

        Assert.Equal(1, tools.Runs);
        Assert.False(tools.RanOnHost);
        Assert.DoesNotContain("Real-machine", model.Seen[0][0].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR52RunReportsThinkingToolStepsAndContextAsItGoes()
    {
        var tools = new FakeTools();
        var model = new ScriptedModel(turns => turns.Any(turn => turn.Role == "tool")
            ? new ModelAnswer("The value is 42.", [], 900, 5, "p", Reasoning: "I have the value now.", ContextTokens: 8000)
            : CallTool("lookup", ("key", "answer")) with { Reasoning = "I should look it up.", InputTokens = 400, ContextTokens = 8000 });
        var loop = Loop(model, tools);
        var reports = new List<AgentProgress>();

        var result = await loop.RunAsync(
            "what is the answer?",
            "alice",
            "run-progress",
            null,
            CancellationToken.None,
            onProgress: (progress, _) =>
            {
                reports.Add(progress);
                return Task.CompletedTask;
            });

        // One report after each answer and each tool call, so the page can show steps while the run goes.
        Assert.Equal(3, reports.Count);
        Assert.Equal(new AgentStep(AgentActivity.Thinking, "I should look it up."), reports[0].Steps.Single());
        Assert.Equal(new ContextUse(400, 8000, false), reports[0].Context);
        Assert.Equal(new AgentStep(AgentActivity.Tool, "lookup key=answer → done"), reports[1].Steps[1]);
        Assert.NotNull(result.Activity);
        Assert.Equal(
            [AgentActivity.Thinking, AgentActivity.Tool, AgentActivity.Thinking],
            result.Activity.Select(step => step.Kind));
        Assert.Equal(new ContextUse(900, 8000, false), result.Context);
    }

    [Fact]
    public async Task FR52HeldCallShowsAsWaitingForApprovalInTheSteps()
    {
        var tools = new FakeTools();
        var model = new ScriptedModel(turns => turns.Any(turn => turn.Role == "tool")
            ? new ModelAnswer("Proposed.", [], 1, 1, "p")
            : CallTool("write_note", ("text", "hello\nworld")));
        var loop = Loop(model, tools);

        var result = await loop.RunAsync("save a note", "alice", "run-held-steps", null, CancellationToken.None);

        Assert.NotNull(result.Activity);
        Assert.Contains(new AgentStep(AgentActivity.Tool, "write_note text=(11 characters) → waiting for approval"), result.Activity);
    }

    private static AgentLoop Loop(ILlmClient model, FakeTools tools, InMemoryApprovalStore? approvals = null, InMemoryAuditLog? audit = null)
    {
        var registry = new ToolRegistry([tools]);
        return new AgentLoop(
            model,
            registry,
            registry,
            registry,
            approvals ?? new InMemoryApprovalStore(),
            audit ?? new InMemoryAuditLog(),
            new FakeClock(Start));
    }

    private static ModelAnswer CallTool(string name, params (string Key, string Value)[] arguments) =>
        new(null, [new ModelToolCall("call-" + name, name, arguments.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal))], 1, 1, "p");

    private sealed class ScriptedModel(Func<IReadOnlyList<ChatTurn>, ModelAnswer> respond) : ILlmClient
    {
        public List<IReadOnlyList<ChatTurn>> Seen { get; } = [];

        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ModelAnswer> ChatAsync(IReadOnlyList<ChatTurn> turns, IReadOnlyList<ModelTool> tools, CancellationToken cancellationToken)
        {
            Seen.Add(turns.ToList());
            return Task.FromResult(respond(turns));
        }
    }

    private sealed class FakeTools : IToolProvider
    {
        private static readonly IReadOnlyList<ToolDescriptor> Tools =
        [
            new("lookup", SideEffect.ReadOnly, ["key"], "Look up a value."),
            new("write_note", SideEffect.Write, ["text"], "Write a note."),
        ];

        public int Runs { get; private set; }

        public IReadOnlyDictionary<string, string> LastInputs { get; private set; } = new Dictionary<string, string>();

        public bool RanOnHost { get; private set; }

        public ToolDescriptor? Find(string name) => Tools.FirstOrDefault(tool => tool.Name == name);

        public IReadOnlyList<ToolDescriptor> List() => Tools;

        public Task<string> InvokeAsync(string tool, IReadOnlyDictionary<string, string> inputs, string idempotencyKey, CancellationToken cancellationToken)
        {
            Runs++;
            LastInputs = inputs;
            RanOnHost = RunLocation.IsHost;
            return Task.FromResult(tool == "lookup" ? "value-42" : "written");
        }
    }
}
