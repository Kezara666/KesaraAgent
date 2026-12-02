using Agent.Core.Llm;

namespace Agent.Infrastructure.Llm;

/// <summary>
/// Last-resort provider that needs no network and no key. Keeps the system completing tasks
/// when every hosted provider is down or out of budget (FR-4.4). It does not reason; it reports.
/// </summary>
public sealed class OfflineModelProvider : IModelProvider
{
    public const string Id = LlmRouter.OfflineProfileId;

    public string ProviderId => Id;

    public Task<ProviderReply> CompleteAsync(string model, string prompt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var text = "[offline] No model could answer. Each one is unreachable, failed, or has used its daily token budget. "
            + "Check that the model server is running, or pick another model, and try again.";
        return Task.FromResult(new ProviderReply(text, InputTokens: 0, OutputTokens: 0));
    }
}
