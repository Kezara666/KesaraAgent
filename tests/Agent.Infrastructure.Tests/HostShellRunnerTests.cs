using Agent.Core.Shell;
using Agent.Infrastructure.Shell;
using Xunit;

namespace Agent.Infrastructure.Tests;

public sealed class HostShellRunnerTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"agent-host-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("OPENAI_API_KEY", true)]
    [InlineData("GITHUB_TOKEN", true)]
    [InlineData("Agent__Auth__Password", true)]
    [InlineData("ConnectionStrings__Agent", true)]
    [InlineData("db_password", true)]
    [InlineData("PATH", false)]
    [InlineData("USERPROFILE", false)]
    [InlineData("TEMP", false)]
    public void FR17SecretLookingVariablesAreKeptFromHostCommands(string name, bool secret)
    {
        Assert.Equal(secret, HostShellRunner.IsSecretName(name));
    }

    [Fact]
    public void FR17PowerShellProgressNoiseIsDroppedAndErrorsAreKept()
    {
        const string stderr = """
            #< CLIXML
            <Objs Version="1.1.0.1" xmlns="http://schemas.microsoft.com/powershell/2004/04"><Obj S="progress" RefId="0"><TN RefId="0"><T>System.Management.Automation.PSCustomObject</T></TN><MS><I64 N="SourceId">1</I64><PR N="Record"><AV>Preparing modules for first use.</AV></PR></MS></Obj><S S="Error">Get-Item : Cannot find path &apos;C:\x&apos;._x000D__x000A_</S><S S="Error">    + CategoryInfo : ObjectNotFound_x000D__x000A_</S></Objs>
            """;

        var cleaned = HostShellRunner.CleanStandardError(stderr);

        Assert.DoesNotContain("Preparing modules", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("CLIXML", cleaned, StringComparison.Ordinal);
        Assert.Equal("Get-Item : Cannot find path 'C:\\x'.\n    + CategoryInfo : ObjectNotFound", cleaned);
    }

    [Fact]
    public void FR17PlainStandardErrorIsUnchanged()
    {
        Assert.Equal("ls: no such file\n", HostShellRunner.CleanStandardError("ls: no such file\n"));
    }

    [Fact]
    public async Task FR17HostCommandRunsInTheWorkspaceWithoutTheSecretVariables()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var secretName = $"KESARA_TEST_{Guid.NewGuid():N}_API_KEY";
        Environment.SetEnvironmentVariable(secretName, "do-not-show");
        try
        {
            var runner = new HostShellRunner(root);

            var result = await runner.RunAsync(
                new ShellRequest($"(Get-Location).Path; \"secret=[$env:{secretName}]\"; 'ශ්‍රී'", ShellKind.PowerShell, TimeSpan.FromSeconds(60)),
                CancellationToken.None);

            Assert.Equal(0, result.ExitCode);
            Assert.False(result.TimedOut);
            Assert.Contains(Path.GetFullPath(root), result.Stdout, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("secret=[]", result.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("do-not-show", result.Stdout, StringComparison.Ordinal);
            Assert.Contains("ශ්‍රී", result.Stdout, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(secretName, null);
        }
    }

    [Fact]
    public async Task FR17HostCommandReportsTheExitCodeOfAFailedProgram()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var result = await new HostShellRunner(root).RunAsync(
            new ShellRequest("cmd /c exit 7", ShellKind.PowerShell, TimeSpan.FromSeconds(60)),
            CancellationToken.None);

        Assert.Equal(7, result.ExitCode);
    }

    [Fact]
    public async Task FR17HostCommandIsStoppedAtTheTimeLimit()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var result = await new HostShellRunner(root).RunAsync(
            new ShellRequest("Start-Sleep -Seconds 30", ShellKind.PowerShell, TimeSpan.FromSeconds(3)),
            CancellationToken.None);

        Assert.True(result.TimedOut);
        Assert.Null(result.ExitCode);
    }
}
