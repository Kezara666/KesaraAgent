using System.Collections.Concurrent;

namespace Agent.Core.Tasks;

/// <summary>
/// Lets tasks from different chats run side by side, up to <see cref="MaxParallel"/> at once, so a quick question is not
/// stuck behind a long job. Tasks of the same chat still run one after another, because each one builds on the answers
/// before it.
/// </summary>
public sealed class TaskRunGate(int maxParallel = TaskRunGate.DefaultMaxParallel) : IDisposable
{
    public const int DefaultMaxParallel = 4;

    private readonly SemaphoreSlim slots = new(maxParallel, maxParallel);
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> chats = new();

    public int MaxParallel { get; } = maxParallel;

    /// <summary>Runs <paramref name="work"/> once its chat is free and a slot is open.</summary>
    public async Task RunAsync(Guid? conversationId, Func<Task> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        var chat = conversationId is { } id ? chats.GetOrAdd(id, _ => new SemaphoreSlim(1, 1)) : null;
        if (chat is not null)
        {
            await chat.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await work().ConfigureAwait(false);
            }
            finally
            {
                slots.Release();
            }
        }
        finally
        {
            chat?.Release();
        }
    }

    public void Dispose()
    {
        slots.Dispose();
        foreach (var chat in chats.Values)
        {
            chat.Dispose();
        }
    }
}
