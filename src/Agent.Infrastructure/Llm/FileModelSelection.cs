using System.Text.Json;
using Agent.Core.Llm;

namespace Agent.Infrastructure.Llm;

/// <summary>
/// Keeps the picked model in a small JSON file, so the choice survives a restart. The file holds only a profile id,
/// never a provider key. A missing or unreadable file means automatic.
/// </summary>
public sealed class FileModelSelection(string path) : IModelSelection, IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);

    public void Dispose() => gate.Dispose();

    public async Task<string?> GetAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<SelectionFile>(json)?.ProfileId;
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task SetAsync(string? profileId, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var fullPath = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            await File.WriteAllTextAsync(fullPath, JsonSerializer.Serialize(new SelectionFile(profileId)), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private sealed record SelectionFile(string? ProfileId);
}
