namespace Agent.Core.Llm;

/// <summary>
/// A model a provider offers, found by asking the provider. It is not configured until someone picks it.
/// ContextTokens is the model's context window when the provider's list reports it (OpenRouter does), otherwise null.
/// </summary>
public sealed record DiscoveredModel(string ProviderId, string ModelId, int? ContextTokens = null)
{
    /// <summary>The selection key for this model. Provider and model are joined with a bar, which model names never contain.</summary>
    public string Key => ModelKey.For(ProviderId, ModelId);
}

/// <summary>Port for the models each provider offers. Adapters must never return keys or raw provider responses.</summary>
public interface IModelCatalog
{
    Task<IReadOnlyList<DiscoveredModel>> ListAsync(CancellationToken cancellationToken);
}

public static class ModelKey
{
    /// <summary>Budget used for a discovered model that has no configured profile.</summary>
    public const long DiscoveredDailyTokenBudget = 100_000;

    /// <summary>Context size assumed for a discovered model, since providers do not always report it.</summary>
    public const int DiscoveredContextTokens = 32_000;

    public static string For(string providerId, string modelId) => $"{providerId}|{modelId}";

    public static bool TryParse(string key, out string providerId, out string modelId)
    {
        var parts = key.Split('|', 2);
        if (parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0)
        {
            providerId = parts[0];
            modelId = parts[1];
            return true;
        }

        providerId = string.Empty;
        modelId = string.Empty;
        return false;
    }
}
