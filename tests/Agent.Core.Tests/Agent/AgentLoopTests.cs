using Agent.Core.Agent;
using Agent.Core.Approvals;
using Agent.Core.Governance;
using Agent.Core.Llm;
using Agent.Core.Ports;
using Agent.Core.Tests.Fakes;
using Agent.Core.ToolForge;
using Agent.Core.Workflows;
using Agent.Core.Workspace;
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
    public async Task FR53TheOwnersNotesAreInEveryRunsSystemPrompt()
    {
        var model = new ScriptedModel(_ => new ModelAnswer("ok", [], 1, 1, "p"));

        await NotesLoop(model, new NotesWorkspace("Look at Ghidra's example scripts before writing one.")).RunAsync("hi", "alice", "run-notes", null, CancellationToken.None);

        var system = model.Seen[0][0];
        Assert.Equal("system", system.Role);
        Assert.Contains(AgentLoop.NotesFile, system.Content, StringComparison.Ordinal);
        Assert.Contains("Look at Ghidra's example scripts before writing one.", system.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR53WithoutANotesFileTheRunGoesAheadWithoutNotes()
    {
        var model = new ScriptedModel(_ => new ModelAnswer("ok", [], 1, 1, "p"));

        var result = await NotesLoop(model, new NotesWorkspace(null)).RunAsync("hi", "alice", "run-no-notes", null, CancellationToken.None);

        Assert.Equal("ok", result.Text);
        Assert.DoesNotContain(AgentLoop.NotesFile, model.Seen[0][0].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR53LongNotesAreCutToFitTheContextWindow()
    {
        var model = new ScriptedModel(_ => new ModelAnswer("ok", [], 1, 1, "p"));

        await NotesLoop(model, new NotesWorkspace(new string('n', AgentLoop.MaxNotesCharacters + 500) + "END")).RunAsync("hi", "alice", "run-long-notes", null, CancellationToken.None);

        var system = model.Seen[0][0].Content!;
        Assert.DoesNotContain("END", system, StringComparison.Ordinal);
        Assert.Contains("too long", system, StringComparison.Ordinal);
    }

    private static AgentLoop NotesLoop(ILlmClient model, IWorkspaceFileSystem workspace)
    {
        var registry = new ToolRegistry([new FakeTools()]);
        return new AgentLoop(
            model, registry, registry, registry, new InMemoryApprovalStore(), new InMemoryAuditLog(), new FakeClock(Start),
            workspace: workspace);
    }

    private sealed class NotesWorkspace(string? notes) : IWorkspaceFileSystem
    {
        public Task<string> ReadTextAsync(string relativePath, CancellationToken cancellationToken) =>
            notes is not null && relativePath == AgentLoop.NotesFile
                ? Task.FromResult(notes)
                : Task.FromException<string>(new FileNotFoundException(relativePath));

        public Task WriteTextAsync(string relativePath, string content, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task CreateTextAsync(string relativePath, string content, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteTextAsync(string relativePath, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task MoveTextAsync(string fromRelativePath, string toRelativePath, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> ListTextFilesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 9)]
    public async Task FR52ConfiguredStepLimitsReplaceTheDefaults(bool autoApprove, int expected)
    {
        var tools = new FakeTools();
        var model = new ScriptedModel(_ => CallTool("lookup", ("key", "again")));
        var registry = new ToolRegistry([tools]);
        var loop = new AgentLoop(
            model, registry, registry, registry, new InMemoryApprovalStore(), new InMemoryAuditLog(), new FakeClock(Start),
            new AgentStepLimits(approval: 3, auto: 9));

        var result = await loop.RunAsync("loop forever", "alice", "run-limits", null, CancellationToken.None, autoApprove: autoApprove);

        Assert.Equal(expected, result.Steps);
        Assert.Equal(expected, tools.Runs);
    }

    [Theory]
    [InlineData("40", "", 40, AgentLoop.MaxSteps)]
    [InlineData(null, "12", AgentLoop.AutoMaxSteps, 12)]
    [InlineData("0", "5000", 1, AgentStepLimits.Ceiling)]
    [InlineData("many", "-3", AgentLoop.AutoMaxSteps, 1)]
    public void FR52StepLimitsFromConfigurationAreReadAndKeptInRange(string? auto, string? approval, int expectedAuto, int expectedApproval)
    {
        var limits = AgentStepLimits.From(approval, auto);

        Assert.Equal((expectedApproval, expectedAuto), (limits.Approval, limits.Auto));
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FR17EveryRunTellsTheModelCommandsRunInPowerShellOnThisComputer(bool autoApprove)
    {
        var model = new ScriptedModel(_ => new ModelAnswer("ok", [], 1, 1, "p"));

        await Loop(model, new FakeTools()).RunAsync("hi", "alice", "run-14", null, CancellationToken.None, autoApprove: autoApprove);

        var system = model.Seen[0][0].Content;
        Assert.Contains("PowerShell on the person's own computer", system, StringComparison.Ordinal);
        // A folder such as "mayhembot_[unknowncheats.me]_" is missing to Test-Path -Path but found with -LiteralPath.
        Assert.Contains("-LiteralPath", system, StringComparison.Ordinal);
        Assert.DoesNotContain("sandbox", system, StringComparison.OrdinalIgnoreCase);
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

    [Fact]
    public async Task FR52ThinkingThatIsStillArrivingIsShownAndThenReplacedByTheAnswer()
    {
        var model = new StreamingModel();
        var reports = new List<AgentProgress>();

        var result = await Loop(model, new FakeTools()).RunAsync(
            "hi",
            "alice",
            "run-live",
            null,
            CancellationToken.None,
            onProgress: (progress, _) =>
            {
                reports.Add(progress);
                return Task.CompletedTask;
            });

        // While the reply arrives, its thinking so far is the last step.
        Assert.Equal(new AgentStep(AgentActivity.Thinking, "Let me"), reports[0].Steps.Single());
        Assert.Equal(new AgentStep(AgentActivity.Thinking, "Let me think."), reports[1].Steps.Single());
        // Once it ends, the finished thinking stands alone; the live copy is gone.
        Assert.Equal(new AgentStep(AgentActivity.Thinking, "Let me think it through."), Assert.Single(result.Activity!));
        Assert.Equal("Hello.", result.Text);
    }

    private sealed class StreamingModel : ILlmClient
    {
        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public async Task<ModelAnswer> ChatAsync(IReadOnlyList<ChatTurn> turns, IReadOnlyList<ModelTool> tools, CancellationToken cancellationToken)
        {
            await ModelReplyWatch.ReportAsync(new ModelStreamUpdate("Let me", string.Empty), cancellationToken);
            await ModelReplyWatch.ReportAsync(new ModelStreamUpdate("Let me think.", string.Empty), cancellationToken);
            return new ModelAnswer("Hello.", [], 1, 1, "p", Reasoning: "Let me think it through.");
        }
    }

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

        public ToolDescriptor? Find(string name) => Tools.FirstOrDefault(tool => tool.Name == name);

        public IReadOnlyList<ToolDescriptor> List() => Tools;

        public Task<string> InvokeAsync(string tool, IReadOnlyDictionary<string, string> inputs, string idempotencyKey, CancellationToken cancellationToken)
        {
            Runs++;
            LastInputs = inputs;
            return Task.FromResult(tool == "lookup" ? "value-42" : "written");
        }
    }
}
