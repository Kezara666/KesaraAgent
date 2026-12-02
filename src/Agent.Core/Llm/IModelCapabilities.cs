namespace Agent.Core.Llm;

/// <summary>
/// Port: whether a model accepts tool definitions. Null means the provider cannot say, and the model is assumed to support them.
/// Adapters must never return keys or raw provider responses.
/// </summary>
public interface IModelCapabilities
{
    Task<bool?> SupportsToolsAsync(string providerId, string model, CancellationToken cancellationToken);
}
