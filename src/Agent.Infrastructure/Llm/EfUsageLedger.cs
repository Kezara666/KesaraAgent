using Agent.Core.Llm;
using Agent.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Agent.Infrastructure.Llm;

/// <summary>Persists daily token usage per profile, so budgets survive restarts (NFR-9).</summary>
public sealed class EfUsageLedger(IDbContextFactory<AgentDbContext> factory) : IUsageLedger
{
    public async Task<long> GetUsedAsync(string profileId, DateOnly day, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var key = day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var row = await db.Usage.AsNoTracking()
            .FirstOrDefaultAsync(usage => usage.ProfileId == profileId && usage.Day == key, cancellationToken)
            .ConfigureAwait(false);
        return row?.Tokens ?? 0;
    }

    /// <summary>
    /// Adds tokens with one atomic update, so tasks running side by side never lose a count. The first use of a profile on
    /// a day inserts the row; when another task inserted it first, the update is simply run again.
    /// </summary>
    public async Task AddAsync(string profileId, DateOnly day, long tokens, CancellationToken cancellationToken)
    {
        var key = day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        if (await IncrementAsync(profileId, key, tokens, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            db.Usage.Add(new UsageRow { ProfileId = profileId, Day = key, Tokens = tokens });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // Another task created today's row between the update and the insert.
            await IncrementAsync(profileId, key, tokens, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> IncrementAsync(string profileId, string key, long tokens, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var updated = await db.Usage
            .Where(usage => usage.ProfileId == profileId && usage.Day == key)
            .ExecuteUpdateAsync(set => set.SetProperty(usage => usage.Tokens, usage => usage.Tokens + tokens), cancellationToken)
            .ConfigureAwait(false);
        return updated > 0;
    }
}
