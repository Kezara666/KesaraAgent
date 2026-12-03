using Agent.Core.Agent;
using Agent.Core.Llm;

namespace Agent.Core.Tasks;

/// <summary>
/// Runs one queued task to a terminal state through the agent loop. Failures are recorded on the task, not thrown,
/// so one bad task never stops the worker. A task a person stops through <see cref="TaskCancellations"/> ends as
/// Cancelled, with the steps it took so far.
/// </summary>
public sealed class TaskProcessor(ITaskStore store, AgentLoop agent, TimeProvider clock, TaskCancellations? cancellations = null)
{
    private const int MaxConversationTasks = 100;
    private const int MaxHistoryTurns = 10;
    private const int MaxAnswerCharacters = 2000;

    /// <summary>Error stored on a task whose final answer came from the offline fallback.</summary>
    public const string NoModelAnsweredError = "NoModelAnswered";

    /// <summary>Result stored on a task that a person stopped.</summary>
    public const string StoppedText = "Stopped.";

    public async Task ProcessAsync(Guid taskId, CancellationToken stoppingToken)
    {
        // The run's token fires on a person's Stop or when the host shuts down. It is registered before the task is read,
        // so a Stop that arrives while the task starts is not lost. Saving the outcome uses the host token only, so a
        // stopped task is still recorded.
        using var registration = cancellations?.Register(taskId, stoppingToken);
        var cancellationToken = registration?.Token ?? stoppingToken;
        var task = await store.GetAsync(taskId, stoppingToken).ConfigureAwait(false);
        if (task is null || task.Status != AgentTaskStatus.Queued)
        {
            return;
        }

        try
        {
            await RunAsync(task, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
        {
            var current = await store.GetAsync(taskId, stoppingToken).ConfigureAwait(false) ?? task;
            var stopped = current with
            {
                Status = AgentTaskStatus.Cancelled,
                Result = StoppedText,
                UpdatedAt = clock.GetUtcNow(),
            };
            await store.UpdateAsync(stopped, stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task RunAsync(AgentTask task, CancellationToken cancellationToken)
    {
        var running = task with { Status = AgentTaskStatus.Running, UpdatedAt = clock.GetUtcNow() };
        await store.UpdateAsync(running, cancellationToken).ConfigureAwait(false);

        // Each step is saved as it happens, so a person watching the task sees the thinking and the tool calls live.
        async Task SaveProgressAsync(AgentProgress progress, CancellationToken token)
        {
            running = running with { Activity = progress.Steps, Context = progress.Context, UpdatedAt = clock.GetUtcNow() };
            await store.UpdateAsync(running, token).ConfigureAwait(false);
        }

        try
        {
            var history = await BuildHistoryAsync(task, cancellationToken).ConfigureAwait(false);
            var run = await agent.RunAsync(
                    task.Prompt,
                    "task",
                    task.Id.ToString("N"),
                    traceId: null,
                    cancellationToken,
                    history,
                    task.ConversationId,
                    task.AutoApprove,
                    SaveProgressAsync)
                .ConfigureAwait(false);
            var text = run.PendingApprovals.Count == 0
                ? run.Text
                : $"{run.Text}\n\nWaiting for approval: {string.Join(", ", run.PendingApprovals)}";

            // The offline fallback only says that no model answered. The task did not finish, so it must not look done.
            // The reason each model gave is added, so the person knows what to fix.
            var noModel = run.ModelUsed == LlmRouter.OfflineProfileId;
            if (noModel && run.ModelFailures is { Count: > 0 } failures)
            {
                text += "\n\nWhat happened:\n" + string.Join("\n", failures.Select(failure => "- " + ModelFailureText.Describe(failure)));
            }

            var done = running with
            {
                Status = noModel ? AgentTaskStatus.Failed : AgentTaskStatus.Done,
                Error = noModel ? NoModelAnsweredError : null,
                Result = text,
                Model = run.ModelUsed,
                ModelRequested = run.ModelRequested,
                Activity = run.Activity ?? running.Activity,
                Context = run.Context ?? running.Context,
                UpdatedAt = clock.GetUtcNow(),
            };
            await store.UpdateAsync(done, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Store only the exception type. Messages can carry prompt or secret fragments.
            var failed = running with
            {
                Status = AgentTaskStatus.Failed,
                Error = exception.GetType().Name,
                UpdatedAt = clock.GetUtcNow(),
            };
            await store.UpdateAsync(failed, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Earlier answers in the same conversation, oldest first. Only completed tasks count, and each answer is shortened so
    /// the context stays small.
    /// </summary>
    private async Task<IReadOnlyList<ChatTurn>> BuildHistoryAsync(AgentTask task, CancellationToken cancellationToken)
    {
        if (task.ConversationId is not { } conversationId)
        {
            return [];
        }

        var earlier = await store.ListConversationAsync(conversationId, MaxConversationTasks, cancellationToken).ConfigureAwait(false);
        var completed = earlier
            .Where(item => item.Id != task.Id && item.Status == AgentTaskStatus.Done && item.Result is not null)
            .TakeLast(MaxHistoryTurns)
            .ToList();

        var turns = new List<ChatTurn>();
        foreach (var item in completed)
        {
            turns.Add(new ChatTurn("user", item.Prompt));
            turns.Add(new ChatTurn("assistant", Shorten(item.Result!)));
        }

        return turns;
    }

    private static string Shorten(string text) => text.Length <= MaxAnswerCharacters ? text : text[..MaxAnswerCharacters] + "\n[shortened]";
}
