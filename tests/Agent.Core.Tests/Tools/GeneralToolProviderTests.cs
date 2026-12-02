using Agent.Core.Shell;
using Agent.Core.Tests.Fakes;
using Agent.Core.ToolForge;
using Agent.Core.Tools;
using Agent.Core.Web;
using Xunit;

namespace Agent.Core.Tests.Tools;

public sealed class GeneralToolProviderTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 7, 12, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task TimeToolReturnsTheClockInUtc()
    {
        var tools = new GeneralToolProvider(new RecordingShell(), new RecordingWeb(), new FakeClock(Start));

        var output = await tools.InvokeAsync(GeneralToolProvider.TimeName, new Dictionary<string, string>(), "k", CancellationToken.None);

        Assert.Equal("2026-11-07 12:30:00 UTC", output);
    }

    [Fact]
    public void WebFetchAndShellAreHeldForApprovalAndTheClockIsNot()
    {
        var tools = new GeneralToolProvider(new RecordingShell(), new RecordingWeb(), new FakeClock(Start));

        Assert.Equal(SideEffect.ReadOnly, tools.Find(GeneralToolProvider.TimeName)!.SideEffect);
        Assert.Equal(SideEffect.ExternalSend, tools.Find(GeneralToolProvider.WebFetchName)!.SideEffect);
        Assert.Equal(SideEffect.Write, tools.Find(GeneralToolProvider.ShellName)!.SideEffect);
    }

    [Fact]
    public async Task WebFetchPassesTheAddressToTheFetcher()
    {
        var web = new RecordingWeb();
        var tools = new GeneralToolProvider(new RecordingShell(), web, new FakeClock(Start));

        var output = await tools.InvokeAsync(
            GeneralToolProvider.WebFetchName,
            new Dictionary<string, string> { ["url"] = "https://example.com/page" },
            "k",
            CancellationToken.None);

        Assert.Equal("https://example.com/page", web.LastUrl?.ToString());
        Assert.Equal("page text", output);
    }

    [Fact]
    public async Task WebFetchRefusesAnInvalidAddress()
    {
        var tools = new GeneralToolProvider(new RecordingShell(), new RecordingWeb(), new FakeClock(Start));

        await Assert.ThrowsAsync<ArgumentException>(() => tools.InvokeAsync(
            GeneralToolProvider.WebFetchName,
            new Dictionary<string, string> { ["url"] = "not a url" },
            "k",
            CancellationToken.None));
    }

    [Theory]
    [InlineData("curl https://example.com")]
    [InlineData("ls | grep secret")]
    [InlineData("git push origin main")]
    [InlineData("/bin/sh -c id")]
    public async Task ShellRefusesCommandsThePolicyDoesNotAllowWithoutRunningThem(string command)
    {
        var shell = new RecordingShell();
        var tools = new GeneralToolProvider(shell, new RecordingWeb(), new FakeClock(Start));

        var output = await tools.InvokeAsync(GeneralToolProvider.ShellName, new Dictionary<string, string> { ["command"] = command }, "k", CancellationToken.None);

        Assert.StartsWith("Not run.", output, StringComparison.Ordinal);
        Assert.Null(shell.LastCommand);
    }

    [Fact]
    public async Task ShellRunsAnAllowedCommandAndReportsTheExitCode()
    {
        var shell = new RecordingShell();
        var tools = new GeneralToolProvider(shell, new RecordingWeb(), new FakeClock(Start));

        var output = await tools.InvokeAsync(GeneralToolProvider.ShellName, new Dictionary<string, string> { ["command"] = "ls" }, "k", CancellationToken.None);

        Assert.Equal("ls", shell.LastCommand);
        Assert.StartsWith("Exit code 0.", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Get-ChildItem | Select-Object -First 3")]
    [InlineData("git push origin main")]
    [InlineData("curl https://example.com")]
    public async Task FR17RealMachineShellRunsAnyCommandInPowerShell(string command)
    {
        var shell = new RecordingShell();
        var tools = new GeneralToolProvider(shell, new RecordingWeb(), new FakeClock(Start));

        string output;
        using (RunLocation.Use(host: true))
        {
            output = await tools.InvokeAsync(GeneralToolProvider.ShellName, new Dictionary<string, string> { ["command"] = command }, "k", CancellationToken.None);
        }

        Assert.Equal(command, shell.LastCommand);
        Assert.Equal(ShellKind.PowerShell, shell.LastRequest!.Shell);
        Assert.True(shell.LastRequest.Timeout > TimeSpan.FromMinutes(1));
        Assert.StartsWith("Exit code 0.", output, StringComparison.Ordinal);
    }

    [Fact]
    public void FR17ShellDescriptionSaysWhereTheCommandRuns()
    {
        var tools = new GeneralToolProvider(new RecordingShell(), new RecordingWeb(), new FakeClock(Start));

        Assert.Contains("sandbox", tools.Find(GeneralToolProvider.ShellName)!.Description, StringComparison.Ordinal);
        using (RunLocation.Use(host: true))
        {
            Assert.Contains("PowerShell", tools.Find(GeneralToolProvider.ShellName)!.Description, StringComparison.Ordinal);
            Assert.Equal(SideEffect.Write, tools.Find(GeneralToolProvider.ShellName)!.SideEffect);
        }
    }

    private sealed class RecordingShell : IShellRunner
    {
        public string? LastCommand { get; private set; }

        public ShellRequest? LastRequest { get; private set; }

        public Task<ShellResult> RunAsync(ShellRequest request, CancellationToken cancellationToken)
        {
            LastCommand = request.Command;
            LastRequest = request;
            return Task.FromResult(new ShellResult(0, "file.txt\n", string.Empty, false));
        }
    }

    private sealed class RecordingWeb : IWebFetcher
    {
        public Uri? LastUrl { get; private set; }

        public Task<string> FetchTextAsync(Uri url, CancellationToken cancellationToken)
        {
            LastUrl = url;
            return Task.FromResult("page text");
        }
    }
}
