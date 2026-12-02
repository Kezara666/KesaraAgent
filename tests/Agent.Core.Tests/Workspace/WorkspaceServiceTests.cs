using Agent.Core.Workspace;
using Xunit;

namespace Agent.Core.Tests.Workspace;

public sealed class WorkspaceServiceTests
{
    [Fact]
    public async Task FR32ListToolReturnsTheWorkspaceFilePaths()
    {
        var files = new InMemoryWorkspaceFiles(new Dictionary<string, string> { ["README.md"] = "a", ["notes/todo.md"] = "b" });
        var tools = new WorkspaceToolProvider(new WorkspaceService(files));

        var output = await tools.InvokeAsync(WorkspaceToolProvider.ListName, new Dictionary<string, string>(), "k", CancellationToken.None);

        Assert.Contains("README.md", output, StringComparison.Ordinal);
        Assert.Contains("notes/todo.md", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR32EditReturnsDiffAndWritesNewContent()
    {
        var files = new InMemoryWorkspaceFiles(new Dictionary<string, string>
        {
            ["notes.md"] = "alpha\nbeta\n",
        });
        var service = new WorkspaceService(files);

        var result = await service.EditAsync("notes.md", "beta", "BETA", CancellationToken.None);

        Assert.Contains("+BETA", result.Diff, StringComparison.Ordinal);
        Assert.Equal("alpha\nBETA\n", files.Contents["notes.md"]);
    }

    [Fact]
    public async Task FR31SearchFindsMatchesAcrossFilesWithLineNumbers()
    {
        var files = new InMemoryWorkspaceFiles(new Dictionary<string, string>
        {
            ["a.md"] = "one\nTODO: fix\n",
            ["b.md"] = "todo later\n",
        });
        var service = new WorkspaceService(files);

        var hits = await service.SearchAsync("todo", limit: 10, CancellationToken.None);

        Assert.Equal(2, hits.Count);
        Assert.Equal(("a.md", 2), (hits[0].Path, hits[0].Line));
        Assert.Equal(("b.md", 1), (hits[1].Path, hits[1].Line));
    }

    [Fact]
    public async Task FR35CreateWritesANewFileAndNeverOverwritesAnExistingOne()
    {
        var files = new InMemoryWorkspaceFiles(new Dictionary<string, string> { ["notes.md"] = "keep me" });
        var service = new WorkspaceService(files);

        await service.CreateAsync("todo.md", "buy milk", CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(() => service.CreateAsync("notes.md", "overwrite", CancellationToken.None));

        Assert.Equal("buy milk", files.Contents["todo.md"]);
        Assert.Equal("keep me", files.Contents["notes.md"]);
    }

    [Fact]
    public async Task DeleteToolRemovesTheFileAndReportsIt()
    {
        var files = new InMemoryWorkspaceFiles(new Dictionary<string, string> { ["old.md"] = "x", ["keep.md"] = "y" });
        var tools = new WorkspaceToolProvider(new WorkspaceService(files));

        var output = await tools.InvokeAsync(WorkspaceToolProvider.DeleteName, new Dictionary<string, string> { ["path"] = "old.md" }, "k", CancellationToken.None);

        Assert.DoesNotContain("old.md", files.Contents.Keys);
        Assert.Contains("keep.md", files.Contents.Keys);
        Assert.StartsWith("Deleted old.md.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MoveToolRenamesTheFileAndKeepsItsContent()
    {
        var files = new InMemoryWorkspaceFiles(new Dictionary<string, string> { ["draft.md"] = "text" });
        var tools = new WorkspaceToolProvider(new WorkspaceService(files));

        var output = await tools.InvokeAsync(
            WorkspaceToolProvider.MoveName,
            new Dictionary<string, string> { ["from"] = "draft.md", ["to"] = "final/notes.md" },
            "k",
            CancellationToken.None);

        Assert.DoesNotContain("draft.md", files.Contents.Keys);
        Assert.Equal("text", files.Contents["final/notes.md"]);
        Assert.Equal("Moved draft.md to final/notes.md.", output);
    }

    [Fact]
    public void FR31ASmallFileIsReadWhole()
    {
        Assert.Equal("a\nb\n", WorkspaceToolProvider.ReadPage("a\nb\n", 1, null));
    }

    [Fact]
    public async Task FR31ALargeFileIsReadInPartsWithANoteOnHowToContinue()
    {
        var lines = Enumerable.Range(1, 2000).Select(number => $"line {number} of the long file").ToList();
        var files = new InMemoryWorkspaceFiles(new Dictionary<string, string> { ["big.txt"] = string.Join('\n', lines) + "\n" });
        var tools = new WorkspaceToolProvider(new WorkspaceService(files));

        var first = await tools.InvokeAsync(WorkspaceToolProvider.ReadName, new Dictionary<string, string> { ["path"] = "big.txt" }, "k", CancellationToken.None);
        var next = int.Parse(System.Text.RegularExpressions.Regex.Match(first, @"offset (\d+)").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        var last = await tools.InvokeAsync(
            WorkspaceToolProvider.ReadName,
            new Dictionary<string, string> { ["path"] = "big.txt", ["offset"] = "1990" },
            "k",
            CancellationToken.None);

        Assert.StartsWith("[Lines 1-", first, StringComparison.Ordinal);
        Assert.Contains("of 2000", first, StringComparison.Ordinal);
        Assert.True(first.Length <= 8100);
        Assert.EndsWith($"line {next - 1} of the long file", first, StringComparison.Ordinal);
        Assert.StartsWith("[Lines 1990-2000 of 2000. This is the end of the file.]", last, StringComparison.Ordinal);
        Assert.EndsWith("line 2000 of the long file", last, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("ten")]
    public async Task FR31AnInvalidOffsetIsRefusedWithAReason(string offset)
    {
        var files = new InMemoryWorkspaceFiles(new Dictionary<string, string> { ["a.txt"] = "x\n" });
        var tools = new WorkspaceToolProvider(new WorkspaceService(files));

        var error = await Assert.ThrowsAsync<ArgumentException>(() => tools.InvokeAsync(
            WorkspaceToolProvider.ReadName,
            new Dictionary<string, string> { ["path"] = "a.txt", ["offset"] = offset },
            "k",
            CancellationToken.None));

        Assert.Contains("offset", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR31ManySearchMatchesAreCountedPerFileInsteadOfCutOffSilently()
    {
        var seed = Enumerable.Range(1, 25).ToDictionary(number => $"svc/s{number}.py", number => "log_event('a')\nlog_event('b')\n");
        var files = new InMemoryWorkspaceFiles(seed);
        var tools = new WorkspaceToolProvider(new WorkspaceService(files));

        var output = await tools.InvokeAsync(WorkspaceToolProvider.SearchName, new Dictionary<string, string> { ["query"] = "log_event" }, "k", CancellationToken.None);

        Assert.Contains("[Showing 20 of 50 matches. Matches in 25 files:]", output, StringComparison.Ordinal);
        Assert.Contains("svc/s25.py (2)", output, StringComparison.Ordinal);
    }

    private sealed class InMemoryWorkspaceFiles(IDictionary<string, string> initial) : IWorkspaceFileSystem
    {
        public Dictionary<string, string> Contents { get; } = new(initial, StringComparer.Ordinal);

        public Task DeleteTextAsync(string relativePath, CancellationToken cancellationToken)
        {
            if (!Contents.Remove(relativePath))
            {
                throw new FileNotFoundException(relativePath);
            }

            return Task.CompletedTask;
        }

        public Task MoveTextAsync(string fromRelativePath, string toRelativePath, CancellationToken cancellationToken)
        {
            if (Contents.ContainsKey(toRelativePath))
            {
                throw new IOException("The destination already exists.");
            }

            Contents[toRelativePath] = Contents[fromRelativePath];
            Contents.Remove(fromRelativePath);
            return Task.CompletedTask;
        }

        public Task<string> ReadTextAsync(string relativePath, CancellationToken cancellationToken) =>
            Task.FromResult(Contents.TryGetValue(relativePath, out var text)
                ? text
                : throw new FileNotFoundException(relativePath));

        public Task CreateTextAsync(string relativePath, string content, CancellationToken cancellationToken)
        {
            if (Contents.ContainsKey(relativePath))
            {
                throw new IOException("The file already exists.");
            }

            Contents[relativePath] = content;
            return Task.CompletedTask;
        }

        public Task WriteTextAsync(string relativePath, string content, CancellationToken cancellationToken)
        {
            Contents[relativePath] = content;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> ListTextFilesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>(Contents.Keys.OrderBy(path => path, StringComparer.Ordinal).ToList());
    }
}
