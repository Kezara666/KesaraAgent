using Agent.Infrastructure.Llm;
using Agent.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Agent.Infrastructure.Tests;

public sealed class EfUsageLedgerTests : IAsyncLifetime
{
    private static readonly DateOnly Day = new(2026, 12, 2);

    private readonly string databasePath = Path.Combine(Path.GetTempPath(), $"agent-usage-{Guid.NewGuid():N}.db");
    private readonly TestFactory factory;

    public EfUsageLedgerTests()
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
    public async Task NFR9UsageAddsUpAcrossCalls()
    {
        var ledger = new EfUsageLedger(factory);

        await ledger.AddAsync("nim-main", Day, 100, CancellationToken.None);
        await ledger.AddAsync("nim-main", Day, 50, CancellationToken.None);

        Assert.Equal(150, await ledger.GetUsedAsync("nim-main", Day, CancellationToken.None));
        Assert.Equal(0, await ledger.GetUsedAsync("nim-main", Day.AddDays(1), CancellationToken.None));
    }

    [Fact]
    public async Task FR85TasksRunningSideBySideNeverLoseOrBreakACount()
    {
        var ledger = new EfUsageLedger(factory);

        // The first use of a model today, from many tasks at once: one inserts the row, the rest add to it.
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => ledger.AddAsync("ollama-main", Day, 10, CancellationToken.None))));

        Assert.Equal(120, await ledger.GetUsedAsync("ollama-main", Day, CancellationToken.None));
    }

    private sealed class TestFactory(DbContextOptions<AgentDbContext> options) : IDbContextFactory<AgentDbContext>
    {
        public AgentDbContext CreateDbContext() => new(options);

        public ValueTask<AgentDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new AgentDbContext(options));
    }
}
