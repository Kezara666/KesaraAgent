using Agent.Core.Agent;
using Xunit;

namespace Agent.Core.Tests.Agent;

public sealed class ToolCallRepairTests
{
    private static readonly string[] Names = ["workspace_read", "workspace_list", "shell_run"];

    [Fact]
    public void FR43TaggedToolCallInTextBecomesACall()
    {
        var (calls, remaining) = ToolCallRepair.FromText(
            "Let me look.\n<tool_call>\n{\"name\": \"workspace_read\", \"arguments\": {\"path\": \"a.txt\"}}\n</tool_call>",
            Names);

        var call = Assert.Single(calls);
        Assert.Equal("workspace_read", call.Name);
        Assert.Equal("a.txt", call.Arguments["path"]);
        Assert.Equal("Let me look.", remaining);
    }

    [Fact]
    public void FR43FencedAndBareJsonCallsAreRecognized()
    {
        var (fenced, _) = ToolCallRepair.FromText("```json\n{\"name\":\"shell_run\",\"parameters\":{\"command\":\"dir\"}}\n```", Names);
        var (bare, remaining) = ToolCallRepair.FromText("{\"function\":{\"name\":\"workspace_list\",\"arguments\":\"{}\"}}", Names);

        Assert.Equal("dir", Assert.Single(fenced).Arguments["command"]);
        Assert.Equal("workspace_list", Assert.Single(bare).Name);
        Assert.Null(remaining);
    }

    [Fact]
    public void FR43JsonForAnUnknownToolIsLeftAsText()
    {
        const string Text = "Here is the config: {\"name\": \"production\", \"arguments\": {}}";

        var (calls, remaining) = ToolCallRepair.FromText(Text, Names);

        Assert.Empty(calls);
        Assert.Equal(Text, remaining);
    }

    [Fact]
    public void FR43NonStringArgumentsArePassedAsJsonText()
    {
        var (calls, _) = ToolCallRepair.FromText("<tool_call>{\"name\":\"shell_run\",\"arguments\":{\"command\":\"x\",\"timeout\":30}}</tool_call>", Names);

        Assert.Equal("30", Assert.Single(calls).Arguments["timeout"]);
    }

    [Theory]
    [InlineData("Workspace-Read", "workspace_read")]
    [InlineData("functions.shell_run", "shell_run")]
    [InlineData("workspace list", "workspace_list")]
    public void FR43MisspelledNamesResolveToOfferedTools(string written, string expected) =>
        Assert.Equal(expected, ToolCallRepair.ResolveName(written, Names));

    [Fact]
    public void FR43CloseNamesAreSuggested() =>
        Assert.Contains("workspace_read", ToolCallRepair.Suggest("workspace_reed", Names));
}
