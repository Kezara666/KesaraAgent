using Agent.Core.Tasks;

namespace Agent.Api.Workers;

/// <summary>
/// Pulls task IDs and runs them. Tasks from different chats run side by side; tasks of one chat run in order
/// (<see cref="TaskRunGate"/>). On start it recovers queued and interrupted work from the database, so a restart never
/// loses a task (see <see cref="TaskRecovery"/>).
/// </summary>
public sealed partial class TaskWorker(
    ITaskDispatcher queue,
    ITaskStore store,
    TaskProcessor processor,
    TaskRunGate gate,
    TimeProvider clock,
    ILogger<TaskWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var recovered = await TaskRecovery.RecoverAsync(store, queue, clock, stoppingToken).ConfigureAwait(false);
            if (recovered > 0)
            {
                LogRecovered(logger, recovered);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        var inFlight = new HashSet<Task>();
        while (!stoppingToken.IsCancellationRequested)
        {
            Guid taskId;
            try
            {
                taskId = await queue.DequeueAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            inFlight.RemoveWhere(run => run.IsCompleted);
            inFlight.Add(RunAsync(taskId, stoppingToken));
        }

        // Running tasks see the stop token and end; anything unfinished is recovered on the next start.
        await Task.WhenAll(inFlight).ConfigureAwait(false);
    }

    private async Task RunAsync(Guid taskId, CancellationToken stoppingToken)
    {
        try
        {
            var task = await store.GetAsync(taskId, stoppingToken).ConfigureAwait(false);
            await gate.RunAsync(
                    task?.ConversationId,
                    () => processor.ProcessAsync(taskId, stoppingToken),
                    stoppingToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping. The task is recovered on the next start.
        }
        catch (Exception exception)
        {
            LogProcessingFailure(logger, exception, taskId);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Recovered {Count} queued task(s) after restart.")]
    private static partial void LogRecovered(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Task {TaskId} could not be processed.")]
    private static partial void LogProcessingFailure(ILogger logger, Exception exception, Guid taskId);
}
