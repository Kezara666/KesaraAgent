using Agent.Core.Agent;
using Agent.Core.Llm;
using Agent.Core.Ports;
using Xunit;

namespace Agent.Core.Tests.Agent;

public sealed class AgentActivityTests
{
    [Fact]
    public void FR52AnswerRecordsThinkingTextBesideToolCallsAndContextUse()
    {
        var activity = new AgentActivity();

        activity.AddAnswer(
            new ModelAnswer("Let me check.", [], 1200, 30, "p", Reasoning: "  The file may be missing.  ", ContextTokens: 32000, ContextTrimmed: true),
            includeText: true);

        Assert.Equal(
            [new AgentStep(AgentActivity.Thinking, "The file may be missing."), new AgentStep(AgentActivity.Message, "Let me check.")],
            activity.Steps);
        Assert.Equal(new ContextUse(1200, 32000, true), activity.Context);
    }

    [Fact]
    public void FR52FinalAnswerTextIsNotRepeatedAsAStep()
    {
        var activity = new AgentActivity();

        activity.AddAnswer(new ModelAnswer("The answer is 4.", [], 10, 2, "p"), includeText: false);

        Assert.Empty(activity.Steps);
        Assert.Equal(new ContextUse(10, 0, false), activity.Context);
    }

    [Fact]
    public void FR52ToolStepShowsShortArgumentsAndOnlyTheLengthOfFileContent()
    {
        var activity = new AgentActivity();
        var call = new ModelToolCall(
            "c1",
            "write_file",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["path"] = "notes/todo.md",
                ["content"] = "secret-looking text that should not be echoed",
            });

        activity.AddTool(call, "done");

        Assert.Equal("write_file path=notes/todo.md content=(45 characters) → done", activity.Steps.Single().Text);
    }

    [Fact]
    public void FR52LongTextAndLongRunsAreCapped()
    {
        var activity = new AgentActivity();
        activity.AddAnswer(new ModelAnswer(null, [], 1, 1, "p", Reasoning: new string('x', AgentActivity.MaxTextCharacters + 500)), includeText: false);
        Assert.Equal(AgentActivity.MaxTextCharacters + 2, activity.Steps[0].Text.Length);

        for (var index = 0; index < AgentActivity.MaxSteps + 20; index++)
        {
            activity.AddTool(new ModelToolCall("c", "lookup", new Dictionary<string, string>(StringComparer.Ordinal)), $"done {index}");
        }

        Assert.Equal(AgentActivity.MaxSteps, activity.Steps.Count);
        Assert.StartsWith("[Earlier steps were removed", activity.Steps[0].Text, StringComparison.Ordinal);
        Assert.Equal($"lookup → done {AgentActivity.MaxSteps + 19}", activity.Steps[^1].Text);
    }
}
