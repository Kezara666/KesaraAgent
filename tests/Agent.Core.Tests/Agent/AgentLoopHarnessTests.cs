using Agent.Core.Agent;
using Agent.Core.Llm;
using Agent.Core.Memory;
using Agent.Core.Ports;
using Agent.Core.Skills;
using Agent.Core.Tests.Fakes;
using Agent.Core.ToolForge;
using Agent.Core.Workflows;
using Xunit;

namespace Agent.Core.Tests.Agent;

/// <summary>The parts of the loop that help small local models: repair, parallel reads, todo, compaction, memory, skills.</summary>
public sealed class AgentLoopHarnessTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task FR43ToolCallWrittenAsTextIsRun()
    {
        var tools = new SlowTools();
        var model = new ScriptedModel(turns => turns.Any(turn => turn.Role == "tool")
            ? new ModelAnswer("Done.", [], 1, 1, "p")
            : new ModelAnswer("<tool_call>{\"name\": \"lookup\", \"arguments\": {\"key\": \"a\"}}</tool_call>", [], 1, 1, "p"));

        var result = await Loop(model, tools).RunAsync("look up a", "alice", "run-1", null, CancellationToken.None);

        Assert.Equal("Done.", result.Text);
        Assert.Equal(["a"], tools.Keys);
    }

    [Fact]
    public async Task FR43MisspelledToolNameIsMatchedAndUnknownNamesGetASuggestion()
    {
        var tools = new SlowTools();
        var calls = 0;
        var model = new ScriptedModel(_ => ++calls switch
        {
            1 => Call(("c1", "Lookup", "a")),
            2 => Call(("c2", "lookupp", "b")),
            _ => new ModelAnswer("Done.", [], 1, 1, "p"),
        });

        await Loop(model, tools).RunAsync("look up", "alice", "run-2", null, CancellationToken.None);

        Assert.Equal(["a"], tools.Keys);
        Assert.Contains(model.Seen.Last(), turn => turn.Role == "tool" && turn.Content!.Contains("Did you mean 'lookup'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FR43ReadOnlyCallsInOneAnswerRunTogetherAndKeepTheirOrder()
    {
        var tools = new SlowTools();
        var model = new ScriptedModel(turns => turns.Any(turn => turn.Role == "tool")
            ? new ModelAnswer("Done.", [], 1, 1, "p")
            : Call(("c1", "lookup", "first"), ("c2", "lookup", "second")));

        await Loop(model, tools).RunAsync("look up two", "alice", "run-3", null, CancellationToken.None);

        Assert.Equal(2, tools.MostAtOnce);
        var results = model.Seen.Last().Where(turn => turn.Role == "tool").ToList();
        Assert.Equal(["c1", "c2"], results.Select(turn => turn.ToolCallId));
        Assert.Equal(["value-first", "value-second"], results.Select(turn => turn.Content));
    }

    [Fact]
    public async Task FR113TodoToolIsKeptByTheLoop()
    {
        var model = new ScriptedModel(turns => turns.Any(turn => turn.Role == "tool")
            ? new ModelAnswer("Planned.", [], 1, 1, "p")
            : new ModelAnswer(null, [new ModelToolCall("t1", "todo", new Dictionary<string, string> { ["items"] = "- [ ] step one" })], 1, 1, "p"));

        await Loop(model, new SlowTools()).RunAsync("plan it", "alice", "run-4", null, CancellationToken.None);

        Assert.Contains(model.Seen.Last(), turn => turn.Role == "tool" && turn.Content == "Todo (0 of 1 done):\n- [ ] step one");
        Assert.Contains("todo tool", model.Seen[0][0].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR43ALongRunIsCompactedBeforeItOutgrowsTheWindow()
    {
        var steps = 0;
        var model = new ScriptedModel(turns =>
        {
            if (turns[0].Content!.StartsWith("You compress", StringComparison.Ordinal))
            {
                return new ModelAnswer("Summary of the lookups.", [], 1, 1, "p");
            }

            // Each answer reports a nearly full window, so the loop compacts once enough turns exist.
            return ++steps < 6
                ? Call(($"c{steps}", "lookup", $"k{steps}")) with { InputTokens = 700, ContextTokens = 1000 }
                : new ModelAnswer("Finished.", [], 1, 1, "p");
        });
        var progress = new List<AgentProgress>();

        var result = await Loop(model, new SlowTools(), new AgentStepLimits(approval: 10)).RunAsync(
            "do many lookups", "alice", "run-5", null, CancellationToken.None,
            onProgress: (update, _) => { progress.Add(update); return Task.CompletedTask; });

        Assert.Equal("Finished.", result.Text);
        Assert.Contains(model.Seen, turns => turns.Any(turn => turn.Content?.Contains("Summary of the lookups.", StringComparison.Ordinal) == true));
        Assert.Contains(progress.Last().Steps, step => step.Text.Contains("were summarized", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FR43NearTheStepLimitTheModelIsToldHowManyStepsAreLeft()
    {
        var calls = 0;
        var model = new ScriptedModel(_ => Call(($"c{++calls}", "lookup", "k")));

        await Loop(model, new SlowTools(), new AgentStepLimits(approval: 4)).RunAsync("loop", "alice", "run-6", null, CancellationToken.None);

        Assert.Contains(model.Seen.SelectMany(turns => turns), turn => turn.Role == "tool" && turn.Content!.Contains("2 model steps left", StringComparison.Ordinal));
        Assert.Contains(model.Seen.SelectMany(turns => turns), turn => turn.Role == "tool" && turn.Content!.Contains("1 model step left", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FR111MemoryAndSkillsAreInTheSystemPrompt()
    {
        var workspace = new InMemoryWorkspace();
        var memory = new MemoryStore(workspace);
        var skills = new SkillLibrary(workspace);
        await memory.AddAsync("user", "Prefers short answers.", CancellationToken.None);
        await skills.CreateAsync("release", "How to cut a release", "1. Tag it.", CancellationToken.None);
        var model = new ScriptedModel(_ => new ModelAnswer("Hi.", [], 1, 1, "p"));
        var registry = new ToolRegistry([new SlowTools(), new MemoryToolProvider(memory), new SkillToolProvider(skills)]);
        var loop = new AgentLoop(model, registry, registry, registry, new InMemoryApprovalStore(), new InMemoryAuditLog(), new FakeClock(Start),
            workspace: workspace, memory: memory, skills: skills);

        await loop.RunAsync("hello", "alice", "run-7", null, CancellationToken.None);

        var system = model.Seen[0][0].Content!;
        Assert.Contains("- Prefers short answers.", system, StringComparison.Ordinal);
        Assert.Contains("- release: How to cut a release", system, StringComparison.Ordinal);
        Assert.Contains("memory tool", system, StringComparison.Ordinal);
        Assert.EndsWith("Now: 2026-12-03 09:00 UTC.", system, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR111MemoryWritesAreHeldForApprovalLikeEveryChange()
    {
        var workspace = new InMemoryWorkspace();
        var memory = new MemoryStore(workspace);
        var model = new ScriptedModel(turns => turns.Any(turn => turn.Role == "tool")
            ? new ModelAnswer("Proposed.", [], 1, 1, "p")
            : new ModelAnswer(null, [new ModelToolCall("m1", "memory", new Dictionary<string, string> { ["action"] = "add", ["target"] = "user", ["content"] = "Likes tea." })], 1, 1, "p"));
        var registry = new ToolRegistry([new MemoryToolProvider(memory)]);
        var loop = new AgentLoop(model, registry, registry, registry, new InMemoryApprovalStore(), new InMemoryAuditLog(), new FakeClock(Start), memory: memory);

        var result = await loop.RunAsync("remember I like tea", "alice", "run-8", null, CancellationToken.None);

        Assert.Single(result.PendingApprovals);
        Assert.Empty(workspace.Files);
    }

    private static AgentLoop Loop(ILlmClient model, SlowTools tools, AgentStepLimits? limits = null)
    {
        var registry = new ToolRegistry([tools]);
        return new AgentLoop(model, registry, registry, registry, new InMemoryApprovalStore(), new InMemoryAuditLog(), new FakeClock(Start), limits);
    }

    private static ModelAnswer Call(params (string Id, string Name, string Key)[] calls) =>
        new(null, calls.Select(call => new ModelToolCall(call.Id, call.Name, new Dictionary<string, string> { ["key"] = call.Key })).ToList(), 1, 1, "p");

    private sealed class ScriptedModel(Func<IReadOnlyList<ChatTurn>, ModelAnswer> respond) : ILlmClient
    {
        public List<IReadOnlyList<ChatTurn>> Seen { get; } = [];

        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ModelAnswer> ChatAsync(IReadOnlyList<ChatTurn> turns, IReadOnlyList<ModelTool> tools, CancellationToken cancellationToken)
        {
            Seen.Add(turns.ToList());
            return Task.FromResult(respond(turns));
        }
    }

    /// <summary>A read-only lookup that takes a moment, so calls that run together overlap.</summary>
    private sealed class SlowTools : IToolProvider
    {
        private static readonly IReadOnlyList<ToolDescriptor> Tools = [new("lookup", SideEffect.ReadOnly, ["key"], "Look up a value.")];
        private readonly object gate = new();
        private int running;

        public List<string> Keys { get; } = [];

        public int MostAtOnce { get; private set; }

        public ToolDescriptor? Find(string name) => Tools.FirstOrDefault(tool => tool.Name == name);

        public IReadOnlyList<ToolDescriptor> List() => Tools;

        public async Task<string> InvokeAsync(string tool, IReadOnlyDictionary<string, string> inputs, string idempotencyKey, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                Keys.Add(inputs["key"]);
                MostAtOnce = Math.Max(MostAtOnce, ++running);
            }

            await Task.Delay(100, cancellationToken);
            lock (gate)
            {
                running--;
            }

            return "value-" + inputs["key"];
        }
    }
}
