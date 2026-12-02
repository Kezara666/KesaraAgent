using Agent.Infrastructure.Workspace;
using Xunit;

namespace Agent.Infrastructure.Tests;

public sealed class LocalWorkspaceFileSystemTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"agent-ws-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
            // The OS cleans the temp folder later.
        }
    }

    [Fact]
    public async Task FR32ScriptsAreListedSoTheAgentCanSeeThem()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "show-pwd.js"), "console.log(process.cwd());");
        File.WriteAllText(Path.Combine(root, "README.md"), "# readme");
        File.WriteAllBytes(Path.Combine(root, "picture.png"), [0x89, 0x50]);

        var files = await new LocalWorkspaceFileSystem(root).ListTextFilesAsync(CancellationToken.None);

        Assert.Contains("show-pwd.js", files);
        Assert.Contains("README.md", files);
        Assert.DoesNotContain("picture.png", files);
    }

    [Fact]
    public async Task FR35DeleteRemovesAnyFileTypeInTheWorkspace()
    {
        Directory.CreateDirectory(Path.Combine(root, "cache"));
        File.WriteAllText(Path.Combine(root, "old.md"), "# old");
        File.WriteAllBytes(Path.Combine(root, "picture.png"), [0x89, 0x50]);
        File.WriteAllText(Path.Combine(root, "cache", "z.tmp"), "junk");
        var fileSystem = new LocalWorkspaceFileSystem(root);

        await fileSystem.DeleteTextAsync("old.md", CancellationToken.None);
        await fileSystem.DeleteTextAsync("picture.png", CancellationToken.None);
        await fileSystem.DeleteTextAsync("cache/z.tmp", CancellationToken.None);

        Assert.False(File.Exists(Path.Combine(root, "old.md")));
        Assert.False(File.Exists(Path.Combine(root, "picture.png")));
        Assert.False(File.Exists(Path.Combine(root, "cache", "z.tmp")));
    }

    [Theory]
    [InlineData(".git/config")]
    [InlineData(".git")]
    [InlineData("bin/Debug/app.dll")]
    [InlineData("src/obj/project.assets.json")]
    [InlineData("web/node_modules/pkg/index.js")]
    public async Task FR35DeleteAndMoveRefuseTheProtectedFolders(string path)
    {
        var fullPath = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, "keep");
        var fileSystem = new LocalWorkspaceFileSystem(root);

        var deleteError = await Assert.ThrowsAsync<ArgumentException>(() => fileSystem.DeleteTextAsync(path, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => fileSystem.MoveTextAsync(path, "moved.txt", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => fileSystem.MoveTextAsync("moved.txt", path, CancellationToken.None));

        Assert.True(File.Exists(fullPath));
        Assert.Contains("cannot be deleted or moved", deleteError.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("docs")]
    [InlineData("docs/")]
    public async Task FR35MovingOntoAFolderPutsTheFileInsideIt(string destination)
    {
        Directory.CreateDirectory(Path.Combine(root, "docs"));
        File.WriteAllText(Path.Combine(root, "a.md"), "alpha");
        var fileSystem = new LocalWorkspaceFileSystem(root);

        await fileSystem.MoveTextAsync("a.md", destination, CancellationToken.None);

        Assert.Equal("alpha", File.ReadAllText(Path.Combine(root, "docs", "a.md")));
        Assert.False(File.Exists(Path.Combine(root, "a.md")));
    }

    [Fact]
    public async Task FR35MovingIntoANewFolderWithATrailingSlashCreatesIt()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "b.md"), "beta");
        var fileSystem = new LocalWorkspaceFileSystem(root);

        await fileSystem.MoveTextAsync("b.md", "notes/", CancellationToken.None);

        Assert.Equal("beta", File.ReadAllText(Path.Combine(root, "notes", "b.md")));
    }

    [Fact]
    public async Task FR35MoveRenamesAnyFileType()
    {
        Directory.CreateDirectory(root);
        File.WriteAllBytes(Path.Combine(root, "logo.png"), [0x89, 0x50]);
        var fileSystem = new LocalWorkspaceFileSystem(root);

        await fileSystem.MoveTextAsync("logo.png", "images/logo.png", CancellationToken.None);

        Assert.Equal([0x89, 0x50], File.ReadAllBytes(Path.Combine(root, "images", "logo.png")));
        Assert.False(File.Exists(Path.Combine(root, "logo.png")));
    }

    [Fact]
    public async Task MoveNeverOverwritesTheDestination()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "a.md"), "A");
        File.WriteAllText(Path.Combine(root, "b.md"), "B");
        var fileSystem = new LocalWorkspaceFileSystem(root);

        await Assert.ThrowsAsync<IOException>(() => fileSystem.MoveTextAsync("a.md", "b.md", CancellationToken.None));

        Assert.Equal("B", File.ReadAllText(Path.Combine(root, "b.md")));
        Assert.True(File.Exists(Path.Combine(root, "a.md")));
    }
}
