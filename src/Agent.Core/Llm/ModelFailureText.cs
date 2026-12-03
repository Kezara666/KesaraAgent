namespace Agent.Core.Llm;

/// <summary>
/// Turns the router's short failure codes ("profile:reason") into a sentence a person can act on. Only the kind of
/// failure is known here; provider messages are never shown, because they can carry account details.
/// </summary>
public static class ModelFailureText
{
    public const string BudgetExhausted = "budget-exhausted";
    public const string ContextTooLong = "context-too-long";
    public const string NoProvider = "no-provider";
    public const string NoTools = "no-tools";

    public static string Describe(string attempt)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        var split = attempt.LastIndexOf(':');
        if (split <= 0)
        {
            return attempt;
        }

        var profile = attempt[..split];
        var reason = attempt[(split + 1)..] switch
        {
            BudgetExhausted => "has used its daily token budget. It works again tomorrow (UTC), or raise its budget.",
            ContextTooLong => "cannot fit this conversation in its context window. Start a new chat or pick a model with a larger window.",
            NoProvider => "has no configured provider.",
            NoTools => "does not support tool calls, so it cannot run this task.",
            nameof(ProviderFailureKind.RateLimited) => "is rate limited by the provider. Wait a little and try again.",
            nameof(ProviderFailureKind.Unavailable) => "did not answer: the server is unreachable, timed out, or returned an error. Check that it is running.",
            nameof(ProviderFailureKind.Rejected) => "refused the request: check its API key and model name.",
            var other => other,
        };
        return $"{profile} {reason}";
    }
}
