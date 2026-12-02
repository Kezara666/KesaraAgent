namespace Agent.Core.Llm;

/// <summary>Port for per-profile daily token usage. Adapters persist it so budgets survive restarts.</summary>
public interface IUsageLedger
{
    Task<long> GetUsedAsync(string profileId, DateOnly day, CancellationToken cancellationToken);

    Task AddAsync(string profileId, DateOnly day, long tokens, CancellationToken cancellationToken);
}

/// <summary>
/// Providers that need no API key, such as a local Ollama server. Their models cost nothing, so they have no daily
/// token budget. The router and the model list both read this set.
/// </summary>
public sealed record UnmeteredProviders(IReadOnlySet<string> Ids);
