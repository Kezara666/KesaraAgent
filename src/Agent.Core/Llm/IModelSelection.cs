namespace Agent.Core.Llm;

/// <summary>
/// The model the person picked while the system runs. Null means automatic: the configured profile order.
/// The router tries the picked profile first and still falls back to the others, so a pick cannot stop the agent.
/// </summary>
public interface IModelSelection
{
    Task<string?> GetAsync(CancellationToken cancellationToken);

    Task SetAsync(string? profileId, CancellationToken cancellationToken);
}
