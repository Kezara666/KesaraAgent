using Agent.Core.Llm;

namespace Agent.Core.Ports;

/// <summary>The agent's view of model access. <see cref="LlmRouter"/> is the production implementation.</summary>
public interface ILlmClient
{
    Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// One model call over a conversation, with the tools the model may use. The default answers from the last user
    /// message and offers no tool calls, so clients that do not support tools keep working.
    /// </summary>
    async Task<ModelAnswer> ChatAsync(IReadOnlyList<ChatTurn> turns, IReadOnlyList<ModelTool> tools, CancellationToken cancellationToken)
    {
        var last = turns.LastOrDefault(turn => turn.Role == "user")?.Content ?? string.Empty;
        var answer = await CompleteAsync(new LlmRequest(last), cancellationToken).ConfigureAwait(false);
        return new ModelAnswer(answer.Text, [], answer.TokensUsed, 0, answer.ProfileId);
    }
}

/// <summary>A conversation answer from the routed model, with the profile that produced it.</summary>
/// ProfileId is the profile that actually answered; it can differ from RequestedProfileId (the picked model, or null for automatic) after a fallback.
/// ChatOnly means the picked model cannot use tools, so the answer was given without them.
/// Reasoning is the model's own thinking, when the provider returns it. ContextTokens is the answering profile's context
/// window (the one the server reports when it can, otherwise the configured size; 0 when unknown), ContextTrimmed says
/// older tool output was shortened so the conversation would fit, and ContextUsed is the prompt size of the call that
/// answered (0 means use InputTokens). Failures lists the models tried before this one, as "profile:reason" codes
/// (ModelFailureText turns them into sentences).
public sealed record ModelAnswer(
    string? Text,
    IReadOnlyList<ModelToolCall> ToolCalls,
    long InputTokens,
    long OutputTokens,
    string ProfileId,
    string? RequestedProfileId = null,
    bool ChatOnly = false,
    string? Reasoning = null,
    int ContextTokens = 0,
    bool ContextTrimmed = false,
    long ContextUsed = 0,
    IReadOnlyList<string>? Failures = null);
