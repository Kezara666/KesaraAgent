namespace Agent.Core.Llm;

/// <summary>What a model has written so far in a reply that is still arriving: its thinking and its answer text.</summary>
public sealed record ModelStreamUpdate(string Reasoning, string Text);

/// <summary>
/// Lets a provider that streams its reply report progress to whoever is waiting for it, without a parameter on every
/// call. The agent loop observes each model call of one run; the observer flows with that run's async calls only, so
/// tasks running side by side never see each other's updates (FR-5.2).
/// </summary>
public static class ModelReplyWatch
{
    private static readonly AsyncLocal<Func<ModelStreamUpdate, CancellationToken, Task>?> Observer = new();

    /// <summary>True when someone is waiting for updates, so a provider can skip building them otherwise.</summary>
    public static bool IsObserved => Observer.Value is not null;

    /// <summary>Observes the model calls made in this async flow until the returned scope is disposed.</summary>
    public static IDisposable Observe(Func<ModelStreamUpdate, CancellationToken, Task> onUpdate)
    {
        ArgumentNullException.ThrowIfNull(onUpdate);
        var previous = Observer.Value;
        Observer.Value = onUpdate;
        return new Scope(previous);
    }

    /// <summary>Sends an update to the observer, if there is one.</summary>
    public static Task ReportAsync(ModelStreamUpdate update, CancellationToken cancellationToken) =>
        Observer.Value?.Invoke(update, cancellationToken) ?? Task.CompletedTask;

    private sealed class Scope(Func<ModelStreamUpdate, CancellationToken, Task>? previous) : IDisposable
    {
        public void Dispose() => Observer.Value = previous;
    }
}
