using Agent.Core.Agent;
using Agent.Core.Tasks;
using Agent.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Agent.Infrastructure.Tests;

public sealed class TaskActivityStoreTests : IAsyncLifetime
{
    private readonly string databasePath = Path.Combine(Path.GetTempPath(), $"agent-activity-{Guid.NewGuid():N}.db");
    private readonly TestFactory factory;

    public TaskActivityStoreTests()
    {
        var options = new DbContextOptionsBuilder<AgentDbContext>()
            .UseSqlite($"Data Source={databasePath}")
            .Options;
        factory = new TestFactory(options);
    }

    public async Task InitializeAsync() =>
        await DatabaseInitializer.EnsureSchemaAsync(factory, CancellationToken.None);

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            File.Delete(databasePath);
        }
        catch (IOException)
        {
            // Released later by the OS temp cleanup.
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task FR52StepsAndContextUseAreSavedAndReadBack()
    {
        var store = new EfTaskStore(factory);
        var now = DateTimeOffset.UtcNow;
        var task = new AgentTask(Guid.CreateVersion7(), "check the files", AgentTaskStatus.Running, null, null, null, now, now);
        await store.AddAsync(task, CancellationToken.None);

        AgentStep[] steps =
        [
            new(AgentActivity.Thinking, "I should list the folder first."),
            new(AgentActivity.Tool, "workspace_list path=. → done"),
        ];
        await store.UpdateAsync(task with { Activity = steps, Context = new ContextUse(2_400, 32_000, true) }, CancellationToken.None);

        var loaded = await store.GetAsync(task.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal(steps, loaded.Activity);
        Assert.Equal(new ContextUse(2_400, 32_000, true), loaded.Context);
    }

    [Fact]
    public async Task FR52ATaskWithNoStepsYetHasNoActivityOrContext()
    {
        var store = new EfTaskStore(factory);
        var now = DateTimeOffset.UtcNow;
        var task = new AgentTask(Guid.CreateVersion7(), "hi", AgentTaskStatus.Queued, null, null, null, now, now);
        await store.AddAsync(task, CancellationToken.None);

        var loaded = await store.GetAsync(task.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Null(loaded.Activity);
        Assert.Null(loaded.Context);
    }

    private sealed class TestFactory(DbContextOptions<AgentDbContext> options) : IDbContextFactory<AgentDbContext>
    {
        public AgentDbContext CreateDbContext() => new(options);

        public ValueTask<AgentDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new AgentDbContext(options));
    }
}
