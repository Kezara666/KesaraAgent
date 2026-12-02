using Agent.Infrastructure.Llm;
using Xunit;

namespace Agent.Infrastructure.Tests;

public sealed class FileModelSelectionTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), $"agent-models-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (IOException)
        {
            // The OS cleans the temp folder later.
        }
    }

    [Fact]
    public async Task ThePickSurvivesANewInstanceAndCanBeCleared()
    {
        var path = Path.Combine(folder, "model-selection.json");
        await new FileModelSelection(path).SetAsync("nim", CancellationToken.None);

        var afterRestart = new FileModelSelection(path);
        Assert.Equal("nim", await afterRestart.GetAsync(CancellationToken.None));

        await afterRestart.SetAsync(null, CancellationToken.None);
        Assert.Null(await afterRestart.GetAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AMissingOrBrokenFileMeansAutomatic()
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "model-selection.json");
        Assert.Null(await new FileModelSelection(path).GetAsync(CancellationToken.None));

        File.WriteAllText(path, "{ not json");
        Assert.Null(await new FileModelSelection(path).GetAsync(CancellationToken.None));
    }
}
