namespace Agent.Core.Shell;

/// <summary>
/// Where commands of the current agent run go: the Docker sandbox (the default) or the person's own computer.
/// The choice flows with the async call, so one task in real-machine mode does not change any other task.
/// </summary>
public static class RunLocation
{
    private static readonly AsyncLocal<bool> Host = new();

    /// <summary>True when commands in this call should run on the host machine instead of the sandbox.</summary>
    public static bool IsHost => Host.Value;

    /// <summary>
    /// Sets the location for the rest of the current call. Dispose the result to restore the previous location.
    /// </summary>
    public static IDisposable Use(bool host)
    {
        var previous = Host.Value;
        Host.Value = host;
        return new Scope(previous);
    }

    private sealed class Scope(bool previous) : IDisposable
    {
        public void Dispose() => Host.Value = previous;
    }
}
