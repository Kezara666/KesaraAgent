using System.Diagnostics;
using System.Text;
using Agent.Core.Shell;

namespace Agent.Infrastructure.Shell;

/// <summary>
/// Runs a command on this computer, in the workspace folder, for an agent run in real-machine mode. The owner turns
/// this on per task. The command sees the machine's environment except variables that look like secrets, so API keys
/// and tokens of the agent itself are not handed to the command. A timeout stops the whole process tree.
/// </summary>
public sealed class HostShellRunner(string workingDirectory) : IShellRunner
{
    private const int MaxOutputCharacters = 64_000;

    private static readonly string[] SecretMarkers =
        ["KEY", "TOKEN", "SECRET", "PASSWORD", "PASSWD", "CREDENTIAL", "CONNECTIONSTRING"];

    private static readonly string[] SecretPrefixes = ["Agent__", "ConnectionStrings__"];

    public async Task<ShellResult> RunAsync(ShellRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        Directory.CreateDirectory(workingDirectory);

        using var process = new Process { StartInfo = BuildStartInfo(request) };
        process.Start();
        process.StandardInput.Close();

        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bound.CancelAfter(request.Timeout);
        var stdout = ReadCappedAsync(process.StandardOutput);
        var stderr = ReadCappedAsync(process.StandardError);
        try
        {
            await process.WaitForExitAsync(bound.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            cancellationToken.ThrowIfCancellationRequested();
            return new ShellResult(null, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false), TimedOut: true);
        }

        return new ShellResult(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false), TimedOut: false);
    }

    /// <summary>True for an environment variable name that should not reach a command: keys, tokens, passwords, and the agent's own settings.</summary>
    public static bool IsSecretName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var upper = name.ToUpperInvariant();
        return SecretMarkers.Any(marker => upper.Contains(marker, StringComparison.Ordinal))
            || SecretPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private ProcessStartInfo BuildStartInfo(ShellRequest request)
    {
        ProcessStartInfo startInfo;
        if (request.Shell == ShellKind.Bash)
        {
            startInfo = new ProcessStartInfo("bash");
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(request.Command);
        }
        else
        {
            startInfo = new ProcessStartInfo(OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh");
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand" })
            {
                startInfo.ArgumentList.Add(argument);
            }

            // Encoded, so quotes and special characters in the command reach PowerShell unchanged. Output is UTF-8.
            // The last line passes on the exit code of a failed program, which PowerShell would otherwise turn into 1.
            var script = "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; $OutputEncoding = [System.Text.Encoding]::UTF8\n"
                + request.Command
                + "\n$agentOk = $?; if (-not $agentOk) { if ($LASTEXITCODE) { exit $LASTEXITCODE } exit 1 }";
            startInfo.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        }

        startInfo.WorkingDirectory = workingDirectory;
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.StandardOutputEncoding = Encoding.UTF8;
        startInfo.StandardErrorEncoding = Encoding.UTF8;

        foreach (var name in startInfo.Environment.Keys.Where(IsSecretName).ToList())
        {
            startInfo.Environment.Remove(name);
        }

        return startInfo;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // The process ended between the check and the kill.
        }
    }

    private static async Task<string> ReadCappedAsync(StreamReader reader)
    {
        // Read to the end even past the cap, so a chatty command never blocks on a full pipe.
        var builder = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
        {
            var remaining = MaxOutputCharacters - builder.Length;
            if (remaining > 0)
            {
                builder.Append(buffer, 0, Math.Min(read, remaining));
            }
        }

        return builder.ToString();
    }
}
