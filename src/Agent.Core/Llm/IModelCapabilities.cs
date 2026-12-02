namespace Agent.Core.Llm;

/// <summary>
/// Port: what a provider reports about a model. Null means the provider cannot say, and the configured setting stands.
/// Adapters must never return keys or raw provider responses.
/// </summary>
public interface IModelCapabilities
{
    /// <summary>Whether the model accepts tool definitions. Null means it is assumed to support them.</summary>
    Task<bool?> SupportsToolsAsync(string providerId, string model, CancellationToken cancellationToken);

    /// <summary>
    /// The context window the server actually runs the model with, in tokens, covering the prompt and the answer.
    /// Null when the server cannot say; then the profile's configured context size is used.
    /// </summary>
    Task<int?> ContextWindowAsync(string providerId, string model, CancellationToken cancellationToken) => Task.FromResult<int?>(null);
}
