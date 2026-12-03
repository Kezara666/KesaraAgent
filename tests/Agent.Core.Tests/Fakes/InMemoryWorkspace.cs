using Agent.Core.Workspace;

namespace Agent.Core.Tests.Fakes;

/// <summary>A workspace held in a dictionary, with the same create, write, and delete rules as the real one.</summary>
public sealed class InMemoryWorkspace : IWorkspaceFileSystem
{
    public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

    public Task<string> ReadTextAsync(string relativePath, CancellationToken cancellationToken) =>
        Files.TryGetValue(relativePath, out var text)
            ? Task.FromResult(text)
            : Task.FromException<string>(new FileNotFoundException(relativePath));

    public Task WriteTextAsync(string relativePath, string content, CancellationToken cancellationToken)
    {
        if (!Files.ContainsKey(relativePath))
        {
            return Task.FromException(new FileNotFoundException(relativePath));
        }

        Files[relativePath] = content;
        return Task.CompletedTask;
    }

    public Task CreateTextAsync(string relativePath, string content, CancellationToken cancellationToken)
    {
        if (!Files.TryAdd(relativePath, content))
        {
            return Task.FromException(new IOException("The file already exists."));
        }

        return Task.CompletedTask;
    }

    public Task DeleteTextAsync(string relativePath, CancellationToken cancellationToken) =>
        Files.Remove(relativePath) ? Task.CompletedTask : Task.FromException(new FileNotFoundException(relativePath));

    public Task MoveTextAsync(string fromRelativePath, string toRelativePath, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<string>> ListTextFilesAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>(Files.Keys.Order(StringComparer.Ordinal).ToList());
}
