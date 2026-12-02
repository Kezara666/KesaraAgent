namespace Agent.Infrastructure.Llm;

/// <summary>Configuration shape for a model profile. Converted to the Core record at startup.</summary>
public sealed class ModelProfileOptions
{
    public string Id { get; set; } = string.Empty;

    public string ProviderId { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    public bool SupportsToolCalling { get; set; }

    public int ContextTokens { get; set; } = 8000;

    /// <summary>
    /// Tokens this profile may use per UTC day. When it is not set, a provider that needs an API key gets
    /// <see cref="HostedDailyTokenBudget"/> (free tiers have quotas) and a provider with no key, such as a local Ollama
    /// server, is unlimited, because it costs nothing.
    /// </summary>
    public long? DailyTokenBudget { get; set; }

    public const long HostedDailyTokenBudget = 100_000;

    public bool Enabled { get; set; } = true;

    /// <summary>Tries for rate-limit and server failures on this profile before the next profile is used.</summary>
    public int MaxAttempts { get; set; } = 1;
}
