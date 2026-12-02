using Agent.Core.Shell;
using Xunit;

namespace Agent.Core.Tests.Shell;

public sealed class RoutingShellRunnerTests
{
    private static readonly ShellRequest Request = new("echo hi", ShellKind.PowerShell, TimeSpan.FromSeconds(5));

    [Fact]
    public async Task FR17CommandsGoToTheSandboxUnlessTheRunIsOnTheRealMachine()
    {
        var sandbox = new NamedShell("sandbox");
        var host = new NamedShell("host");
        var runner = new RoutingShellRunner(sandbox, host);

        var outside = await runner.RunAsync(Request, CancellationToken.None);
        ShellResult inside;
        using (RunLocation.Use(host: true))
        {
            inside = await runner.RunAsync(Request, CancellationToken.None);
        }

        var after = await runner.RunAsync(Request, CancellationToken.None);

        Assert.Equal("sandbox", outside.Stdout);
        Assert.Equal("host", inside.Stdout);
        Assert.Equal("sandbox", after.Stdout);
    }

    [Fact]
    public async Task FR17RealMachineInOneRunDoesNotReachAnotherRun()
    {
        var runner = new RoutingShellRunner(new NamedShell("sandbox"), new NamedShell("host"));
        var hostEntered = new TaskCompletionSource();
        var otherDone = new TaskCompletionSource();

        async Task<string> HostRunAsync()
        {
            using var location = RunLocation.Use(host: true);
            hostEntered.SetResult();
            await otherDone.Task;
            return (await runner.RunAsync(Request, CancellationToken.None)).Stdout;
        }

        async Task<string> OtherRunAsync()
        {
            await hostEntered.Task;
            var result = (await runner.RunAsync(Request, CancellationToken.None)).Stdout;
            otherDone.SetResult();
            return result;
        }

        var results = await Task.WhenAll(Task.Run(HostRunAsync), Task.Run(OtherRunAsync));

        Assert.Equal("host", results[0]);
        Assert.Equal("sandbox", results[1]);
    }

    private sealed class NamedShell(string name) : IShellRunner
    {
        public Task<ShellResult> RunAsync(ShellRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new ShellResult(0, name, string.Empty, false));
    }
}
