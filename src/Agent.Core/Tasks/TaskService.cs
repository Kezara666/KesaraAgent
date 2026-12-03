namespace Agent.Core.Tasks;

/// <summary>Accepts, reads, and lists tasks. Submission is idempotent when a key is supplied (FR-8.5).</summary>
public sealed class TaskService(ITaskStore store, ITaskDispatcher queue, TimeProvider clock, TaskCancellations? cancellations = null)
{
    public const int MaxPromptLength = 4000;

    /// <summary>
    /// Accepts a task. If the idempotency key was already used, returns the existing task
    /// and <c>Created</c> is false. With <paramref name="autoApprove"/>, the agent runs tools that change data without
    /// holding them. The caller must already have checked that the person may turn it on.
    /// </summary>
    public async Task<SubmitResult> SubmitAsync(
        string prompt,
        string? idempotencyKey,
        CancellationToken cancellationToken,
        Guid? conversationId = null,
        bool autoApprove = false)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            throw new ArgumentException("Prompt is required.", nameof(prompt));
        }

        if (prompt.Length > MaxPromptLength)
        {
            throw new ArgumentException($"Prompt must be {MaxPromptLength} characters or fewer.", nameof(prompt));
        }

        if (idempotencyKey is not null)
        {
            var existing = await store.FindByIdempotencyKeyAsync(idempotencyKey, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                return new SubmitResult(existing, Created: false);
            }
        }

        var now = clock.GetUtcNow();
        var task = new AgentTask(
            Guid.CreateVersion7(),
            prompt,
            AgentTaskStatus.Queued,
            idempotencyKey,
            Result: null,
            Error: null,
            CreatedAt: now,
            UpdatedAt: now,
            ConversationId: conversationId,
            AutoApprove: autoApprove);

        await store.AddAsync(task, cancellationToken).ConfigureAwait(false);
        await queue.EnqueueAsync(task.Id, cancellationToken).ConfigureAwait(false);

        return new SubmitResult(task, Created: true);
    }

    public Task<AgentTask?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        store.GetAsync(id, cancellationToken);

    public Task<IReadOnlyList<AgentTask>> ListAsync(int limit, CancellationToken cancellationToken) =>
        store.ListAsync(limit, cancellationToken);

    public Task<bool> IsStoreAvailableAsync(CancellationToken cancellationToken) =>
        store.IsAvailableAsync(cancellationToken);

    /// <summary>
    /// Stops a task. A queued task is marked Cancelled at once and never runs. A running task is told to stop: its model
    /// call or command is cancelled, and the processor marks it Cancelled. A finished task is left as it is.
    /// </summary>
    public async Task<CancelResult> CancelAsync(Guid id, CancellationToken cancellationToken)
    {
        var task = await store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        switch (task?.Status)
        {
            case null:
                return new CancelResult(CancelOutcome.NotFound, null);

            case AgentTaskStatus.Running when cancellations?.Cancel(id) == true:
                return new CancelResult(CancelOutcome.Stopping, task);

            case AgentTaskStatus.Queued or AgentTaskStatus.Running:
                // A queued task, or one marked Running that no run here owns any more (for example after a crash).
                var cancelled = task with { Status = AgentTaskStatus.Cancelled, Result = TaskProcessor.StoppedText, UpdatedAt = clock.GetUtcNow() };
                await store.UpdateAsync(cancelled, cancellationToken).ConfigureAwait(false);
                // The worker may have picked the task up in the meantime. Its run token stops it then.
                cancellations?.Cancel(id);
                return new CancelResult(CancelOutcome.Cancelled, cancelled);

            default:
                return new CancelResult(CancelOutcome.AlreadyFinished, task);
        }
    }
}

/// <summary>What a Stop request did.</summary>
public enum CancelOutcome
{
    /// <summary>No task has that id.</summary>
    NotFound,

    /// <summary>The task was not running and is now Cancelled.</summary>
    Cancelled,

    /// <summary>The task is running and has been told to stop. It ends as Cancelled shortly.</summary>
    Stopping,

    /// <summary>The task had already finished.</summary>
    AlreadyFinished,
}

/// <summary>The outcome of a Stop request and the task as it was then.</summary>
public sealed record CancelResult(CancelOutcome Outcome, AgentTask? Task);

/// <summary>Result of a submission. <c>Created</c> is false when an idempotent retry matched an existing task.</summary>
public sealed record SubmitResult(AgentTask Task, bool Created);
