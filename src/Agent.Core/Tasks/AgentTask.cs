using Agent.Core.Agent;

namespace Agent.Core.Tasks;

/// <summary>A unit of work submitted by a client and processed by the agent.</summary>
/// <param name="Id">Time-ordered identifier (UUIDv7).</param>
/// <param name="Prompt">The user's request, as submitted.</param>
/// <param name="Status">Current lifecycle state.</param>
/// <param name="IdempotencyKey">Client-supplied key that makes submission safe to retry.</param>
/// <param name="Result">Output when the task is done.</param>
/// <param name="Error">Short, non-sensitive failure reason when the task failed.</param>
/// <param name="CreatedAt">When the task was accepted.</param>
/// <param name="UpdatedAt">When the task last changed state.</param>
/// <param name="ConversationId">The conversation this task belongs to. Earlier tasks in it are given to the model as context.</param>
/// <param name="Model">The profile that wrote the result, once the task is done.</param>
/// <param name="ModelRequested">The model the person picked when the task ran, or null for automatic.</param>
/// <param name="AutoApprove">True when the person turned on auto mode: tool calls that change data run without a separate approval.</param>
/// <param name="RealMachine">True when commands run on the host computer instead of the sandbox.</param>
/// <param name="Activity">What the agent thought and did, step by step. Updated while the task runs.</param>
/// <param name="Context">How full the model's context was on its latest call, or null before the first call.</param>
public sealed record AgentTask(
    Guid Id,
    string Prompt,
    AgentTaskStatus Status,
    string? IdempotencyKey,
    string? Result,
    string? Error,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    Guid? ConversationId = null,
    string? Model = null,
    string? ModelRequested = null,
    bool AutoApprove = false,
    bool RealMachine = false,
    IReadOnlyList<AgentStep>? Activity = null,
    ContextUse? Context = null);
