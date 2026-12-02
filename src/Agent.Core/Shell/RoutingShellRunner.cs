namespace Agent.Core.Shell;

/// <summary>
/// Sends each command to the sandbox, or to the host when the current run is in real-machine mode
/// (<see cref="RunLocation.IsHost"/>). Everything outside a real-machine run stays in the sandbox.
/// </summary>
public sealed class RoutingShellRunner(IShellRunner sandbox, IShellRunner host) : IShellRunner
{
    public Task<ShellResult> RunAsync(ShellRequest request, CancellationToken cancellationToken) =>
        RunLocation.IsHost
            ? host.RunAsync(request, cancellationToken)
            : sandbox.RunAsync(request, cancellationToken);
}
