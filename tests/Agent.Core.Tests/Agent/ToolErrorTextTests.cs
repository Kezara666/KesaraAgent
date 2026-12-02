using Agent.Core.Agent;
using Agent.Core.Workspace;
using Xunit;

namespace Agent.Core.Tests.Agent;

public sealed class ToolErrorTextTests
{
    [Fact]
    public void FR17APatchFailureTellsTheModelWhyAndWhatToDo()
    {
        var text = ToolErrorText.For(new PatchException("The search text was not found in the file."));

        Assert.StartsWith("Error: The search text was not found in the file.", text, StringComparison.Ordinal);
        Assert.Contains("workspace_read", text, StringComparison.Ordinal);
    }

    [Fact]
    public void FR17AMissingFileNeverShowsTheMachinePath()
    {
        var text = ToolErrorText.For(new FileNotFoundException(@"Could not find file 'C:\Users\someone\secret\x.txt'."));

        Assert.DoesNotContain(@"C:\Users", text, StringComparison.Ordinal);
        Assert.Contains("does not exist", text, StringComparison.Ordinal);
        Assert.Contains("workspace_list", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("The file already exists.", true)]
    [InlineData("Only .js, .py, and .sh scripts can be run.", true)]
    [InlineData(@"Access to the path 'C:\Agent\data\agent.db' is denied.", false)]
    [InlineData("Could not open '/home/user/.ssh/id_rsa'.", false)]
    [InlineData(@"The network path \\server\share was not found.", false)]
    public void FR17AppMessagesArePassedOnAndPathsAreNot(string message, bool shown)
    {
        var text = ToolErrorText.For(new IOException(message));

        Assert.Equal(shown, text.Contains(message, StringComparison.Ordinal));
        Assert.StartsWith("Error:", text, StringComparison.Ordinal);
    }

    [Fact]
    public void FR17AnUnknownFailureShowsOnlyItsType()
    {
        var text = ToolErrorText.For(new FormatException("secret detail"));

        Assert.Equal("Error: the tool failed (FormatException).", text);
    }

    [Fact]
    public void FR17ALongMessageIsShortened()
    {
        var text = ToolErrorText.For(new ArgumentException(new string('x', 1000)));

        Assert.True(text.Length < 400);
        Assert.EndsWith("...", text, StringComparison.Ordinal);
    }
}
