using System.Collections.Concurrent;

namespace Agent.Core.Tasks;

/// <summary>
/// The stop switch of each running task. The processor registers a task while it runs, and a person's Stop request
/// cancels it: the model call or the command in progress is stopped, and the task ends as Cancelled (FR-8.5).
/// </summary>
public sealed class TaskCancellations
{
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> running = new();

    /// <summary>
    /// Registers a running task. The returned source is cancelled by <see cref="Cancel"/> or when
    /// <paramref name="stopping"/> fires. Dispose it when the task ends; that also removes the registration.
    /// </summary>
    public Registration Register(Guid taskId, CancellationToken stopping)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        running[taskId] = source;
        return new Registration(this, taskId, source);
    }

    /// <summary>Stops a running task. Returns false when the task is not running here.</summary>
    public bool Cancel(Guid taskId)
    {
        if (!running.TryGetValue(taskId, out var source))
        {
            return false;
        }

        try
        {
            source.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private void Remove(Guid taskId, CancellationTokenSource source) =>
        running.TryRemove(new KeyValuePair<Guid, CancellationTokenSource>(taskId, source));

    /// <summary>One running task's token. Disposing it ends the registration.</summary>
    public sealed class Registration(TaskCancellations owner, Guid taskId, CancellationTokenSource source) : IDisposable
    {
        public CancellationToken Token => source.Token;

        public void Dispose()
        {
            owner.Remove(taskId, source);
            source.Dispose();
        }
    }
}
