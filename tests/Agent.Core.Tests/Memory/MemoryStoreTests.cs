using Agent.Core.Memory;
using Agent.Core.Tests.Fakes;
using Xunit;

namespace Agent.Core.Tests.Memory;

public sealed class MemoryStoreTests
{
    [Fact]
    public async Task FR111EntriesAreAddedPatchedAndRemoved()
    {
        var workspace = new InMemoryWorkspace();
        var store = new MemoryStore(workspace);

        await store.AddAsync("memory", "The build uses dotnet 10.", CancellationToken.None);
        await store.AddAsync("memory", "Tests need Docker.", CancellationToken.None);
        await store.PatchAsync("memory", "dotnet 10", "The build uses dotnet 10 with warnings as errors.", CancellationToken.None);
        await store.RemoveAsync("memory", "Docker", CancellationToken.None);

        Assert.Equal("The build uses dotnet 10 with warnings as errors.", workspace.Files[MemoryStore.MemoryFile]);
    }

    [Fact]
    public async Task FR111SnapshotShowsBothFilesWithHowFullTheyAre()
    {
        var store = new MemoryStore(new InMemoryWorkspace());
        await store.AddAsync("memory", "Workspace is a git repository.", CancellationToken.None);
        await store.AddAsync("user", "Replies in Sinhala.", CancellationToken.None);

        var snapshot = await store.SnapshotAsync(CancellationToken.None);

        Assert.Contains("- Workspace is a git repository.", snapshot, StringComparison.Ordinal);
        Assert.Contains("- Replies in Sinhala.", snapshot, StringComparison.Ordinal);
        Assert.Contains($"/{MemoryStore.UserLimit:N0} chars]", snapshot, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR111AnEmptyMemoryAddsNothingToThePrompt() =>
        Assert.Equal(string.Empty, await new MemoryStore(new InMemoryWorkspace()).SnapshotAsync(CancellationToken.None));

    [Fact]
    public async Task FR111AFullMemoryAsksTheModelToMakeRoom()
    {
        var store = new MemoryStore(new InMemoryWorkspace());

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            store.AddAsync("user", new string('a', MemoryStore.UserLimit + 1), CancellationToken.None));

        Assert.Contains("Make room first", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("api_key = abcdefghijklmnop")]
    [InlineData("use sk-abcdefghijklmnopqrstuvwx for calls")]
    [InlineData("hidden​text")]
    public async Task FR111SecretsAndInvisibleTextAreRefused(string entry)
    {
        var workspace = new InMemoryWorkspace();

        await Assert.ThrowsAsync<ArgumentException>(() => new MemoryStore(workspace).AddAsync("memory", entry, CancellationToken.None));
        Assert.Empty(workspace.Files);
    }

    [Fact]
    public async Task FR111PatchNeedsExactlyOneMatchingEntry()
    {
        var store = new MemoryStore(new InMemoryWorkspace());
        await store.AddAsync("memory", "port 5000", CancellationToken.None);
        await store.AddAsync("memory", "port 5001", CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentException>(() => store.PatchAsync("memory", "port", "x", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.RemoveAsync("memory", "nothing", CancellationToken.None));
    }
}
