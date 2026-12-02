using Agent.Core.Llm;

namespace Agent.Infrastructure.Llm;

/// <summary>
/// What the providers report about a model, from every source the app has. Tool support and a local model's running
/// window come from the Ollama server. A hosted model's window comes from its provider's model list, when that list
/// reports it (OpenRouter does; NIM and Gemini do not, so their configured size stands).
/// </summary>
public sealed class ProviderModelCapabilities(IModelCapabilities ollama, IModelCatalog catalog) : IModelCapabilities
{
    // The router asks before every model call. The catalog does not keep a list when one provider failed, so a copy is
    // kept here for a few minutes to avoid asking every provider again on each call.
    private static readonly TimeSpan ListLifetime = TimeSpan.FromMinutes(5);

    private IReadOnlyList<DiscoveredModel>? list;
    private long listedAt;
    public Task<bool?> SupportsToolsAsync(string providerId, string model, CancellationToken cancellationToken) =>
        ollama.SupportsToolsAsync(providerId, model, cancellationToken);

    public async Task<int?> ContextWindowAsync(string providerId, string model, CancellationToken cancellationToken)
    {
        var running = await ollama.ContextWindowAsync(providerId, model, cancellationToken).ConfigureAwait(false);
        if (running is not null)
        {
            return running;
        }

        var listed = list;
        if (listed is null || Environment.TickCount64 - Interlocked.Read(ref listedAt) > ListLifetime.TotalMilliseconds)
        {
            listed = await catalog.ListAsync(cancellationToken).ConfigureAwait(false);
            list = listed;
            Interlocked.Exchange(ref listedAt, Environment.TickCount64);
        }

        return listed.FirstOrDefault(found => found.ProviderId == providerId && Matches(found.ModelId, model))?.ContextTokens;
    }

    // Gemini lists "models/gemini-2.5-flash" while a profile may say "gemini-2.5-flash".
    private static bool Matches(string listed, string configured) =>
        string.Equals(listed, configured, StringComparison.Ordinal)
        || listed.EndsWith("/" + configured, StringComparison.Ordinal);
}
