namespace Agent.Core.Llm;

/// <summary>
/// A tool the model may ask for. The description and the inputs are shown to the model; optional inputs may be left
/// out. The agent checks every call against the registry before anything runs.
/// </summary>
public sealed record ModelTool(
    string Name,
    string Description,
    IReadOnlyList<string> RequiredInputs,
    IReadOnlyList<string>? OptionalInputs = null)
{
    /// <summary>Every input the model can send: the required ones first, then the optional ones.</summary>
    public IReadOnlyList<string> AllInputs => [.. RequiredInputs, .. OptionalInputs ?? []];
}

/// <summary>A tool call the model asked for. Arguments are strings, because the agent maps them to tool inputs.</summary>
public sealed record ModelToolCall(string Id, string Name, IReadOnlyDictionary<string, string> Arguments);

/// <summary>
/// One message in a conversation. <c>Role</c> is system, user, assistant, or tool. Assistant turns may carry tool calls.
/// Tool turns carry the id of the call they answer.
/// </summary>
public sealed record ChatTurn(
    string Role,
    string? Content,
    IReadOnlyList<ModelToolCall>? ToolCalls = null,
    string? ToolCallId = null);

/// <summary>
/// The model's answer: text, tool calls, or both, with the token counts it reported. Reasoning is the model's own
/// thinking before it answered, when the provider returns it (thinking models such as Spark do); otherwise null.
/// ContextInputTokens is set when the answer took more than one call: InputTokens then counts every call, and this is
/// the prompt size of the call that answered.
/// </summary>
public sealed record ChatReply(
    string? Text,
    IReadOnlyList<ModelToolCall> ToolCalls,
    long InputTokens,
    long OutputTokens,
    string? Reasoning = null,
    long? ContextInputTokens = null);
