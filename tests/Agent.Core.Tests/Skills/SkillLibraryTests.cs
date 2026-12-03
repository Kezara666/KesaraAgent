using Agent.Core.Skills;
using Agent.Core.Tests.Fakes;
using Agent.Core.ToolForge;
using Xunit;

namespace Agent.Core.Tests.Skills;

public sealed class SkillLibraryTests
{
    [Fact]
    public async Task FR112CreatedSkillIsListedIndexedAndViewed()
    {
        var workspace = new InMemoryWorkspace();
        var library = new SkillLibrary(workspace);

        await library.CreateAsync("run-tests", "How to run the test suite", "1. dotnet test", CancellationToken.None);

        var listed = Assert.Single(await library.ListAsync(CancellationToken.None));
        Assert.Equal(new SkillSummary("run-tests", "How to run the test suite"), listed);
        Assert.Contains("- run-tests: How to run the test suite", await library.IndexAsync(CancellationToken.None), StringComparison.Ordinal);
        Assert.Contains("1. dotnet test", await library.ViewAsync("run-tests", null, CancellationToken.None), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR112SkillIsPatchedAndDeleted()
    {
        var library = new SkillLibrary(new InMemoryWorkspace());
        await library.CreateAsync("deploy", "Deploy the site", "Run deploy.ps1", CancellationToken.None);

        await library.PatchAsync("deploy", "deploy.ps1", "deploy.ps1 -Prod", CancellationToken.None);
        Assert.Contains("deploy.ps1 -Prod", await library.ViewAsync("deploy", null, CancellationToken.None), StringComparison.Ordinal);

        await library.DeleteAsync("deploy", CancellationToken.None);
        Assert.Empty(await library.ListAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("Has Spaces")]
    [InlineData("")]
    public async Task FR112BadSkillNamesAreRefused(string name) =>
        await Assert.ThrowsAsync<ArgumentException>(() => new SkillLibrary(new InMemoryWorkspace()).CreateAsync(name, "d", "b", CancellationToken.None));

    [Fact]
    public async Task FR112FilesOutsideTheSkillFolderCannotBeViewed()
    {
        var library = new SkillLibrary(new InMemoryWorkspace());
        await library.CreateAsync("notes", "Notes", "Body", CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentException>(() => library.ViewAsync("notes", "../../MEMORY.md", CancellationToken.None));
    }

    [Fact]
    public void FR112ReadingSkillsRunsAtOnceAndChangingThemIsAWrite()
    {
        var tools = new SkillToolProvider(new SkillLibrary(new InMemoryWorkspace()));

        Assert.Equal(SideEffect.ReadOnly, tools.Find(SkillToolProvider.ViewName)!.SideEffect);
        Assert.Equal(SideEffect.Write, tools.Find(SkillToolProvider.ManageName)!.SideEffect);
    }
}
