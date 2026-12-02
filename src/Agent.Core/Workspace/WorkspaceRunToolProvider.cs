using System.Text.RegularExpressions;
using Agent.Core.Shell;
using Agent.Core.ToolForge;
using Agent.Core.Workflows;

namespace Agent.Core.Workspace;

/// <summary>
/// Runs a script from the workspace in the sandbox. Running code is a change, so the agent holds every run for approval
/// before this provider is reached. The run has no network and can write only to the workspace (SRS sandbox rules).
/// In real-machine mode (<see cref="RunLocation.IsHost"/>) the script runs on the person's computer with the
/// interpreters installed there, PowerShell scripts included, and a longer time limit.
/// </summary>
public sealed partial class WorkspaceRunToolProvider(IShellRunner shell) : IToolProvider
{
    public const string RunName = "workspace_run";

    private const int MaxOutputCharacters = 8000;
    private static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan HostRunTimeout = TimeSpan.FromMinutes(10);

    // Only these interpreters, so a run cannot start arbitrary programs. Each maps to the command the sandbox runs.
    private static readonly Dictionary<string, string> Interpreters = new(StringComparer.Ordinal)
    {
        [".js"] = "node",
        [".py"] = "python3",
        [".sh"] = "sh",
    };

    // On the host, the interpreters as Windows names them. Each command runs inside PowerShell in the workspace folder.
    private static readonly Dictionary<string, string> HostInterpreters = new(StringComparer.Ordinal)
    {
        [".js"] = "node",
        [".py"] = "python",
        [".sh"] = "bash",
        [".ps1"] = "powershell -NoProfile -ExecutionPolicy Bypass -File",
    };

    private static readonly IReadOnlyList<ToolDescriptor> Tools =
    [
        new(RunName, SideEffect.Write, ["path"], "Run a script (.js, .py, or .sh) from the workspace in a sandbox with no network."),
    ];

    private static readonly IReadOnlyList<ToolDescriptor> HostTools =
    [
        new(RunName, SideEffect.Write, ["path"], "Run a script (.js, .py, .sh, or .ps1) from the workspace on the person's computer, with network access."),
    ];

    [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9_./-]{0,200}$")]
    private static partial Regex SafePath();

    public ToolDescriptor? Find(string name) => List().FirstOrDefault(tool => tool.Name == name);

    public IReadOnlyList<ToolDescriptor> List() => RunLocation.IsHost ? HostTools : Tools;

    public async Task<string> InvokeAsync(string tool, IReadOnlyDictionary<string, string> inputs, string idempotencyKey, CancellationToken cancellationToken)
    {
        if (tool != RunName)
        {
            throw new InvalidOperationException("The tool is not available.");
        }

        var path = inputs.TryGetValue("path", out var value) ? value : string.Empty;
        var host = RunLocation.IsHost;
        var request = host
            ? new ShellRequest(BuildHostCommand(path), ShellKind.PowerShell, HostRunTimeout)
            : new ShellRequest(BuildCommand(path), ShellKind.Bash, RunTimeout);
        var result = await shell.RunAsync(request, cancellationToken).ConfigureAwait(false);

        if (result.TimedOut)
        {
            return "The script did not finish within the time limit and was stopped.";
        }

        var output = $"Exit code {result.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}.\n{result.Stdout}{result.Stderr}";
        return output.Length <= MaxOutputCharacters ? output : output[..MaxOutputCharacters] + "\n[truncated]";
    }

    /// <summary>
    /// The only command this provider can build. The path must be a plain relative path with no spaces or "..", and its
    /// extension must have a known interpreter. Anything else is refused before the sandbox is reached.
    /// </summary>
    public static string BuildCommand(string path) => Build(path, Interpreters, "Only .js, .py, and .sh scripts can be run.");

    /// <summary>The command for a run on the host: the same path rules, with the host interpreters and .ps1 scripts.</summary>
    public static string BuildHostCommand(string path) => Build(path, HostInterpreters, "Only .js, .py, .sh, and .ps1 scripts can be run.");

    private static string Build(string path, Dictionary<string, string> interpreters, string unknownExtension)
    {
        if (string.IsNullOrWhiteSpace(path) || !SafePath().IsMatch(path) || path.Contains("..", StringComparison.Ordinal) || path.StartsWith('/'))
        {
            throw new ArgumentException("The script path must be a plain relative path inside the workspace.", nameof(path));
        }

        var extension = Path.GetExtension(path);
        if (!interpreters.TryGetValue(extension, out var interpreter))
        {
            throw new ArgumentException(unknownExtension, nameof(path));
        }

        return $"{interpreter} {path}";
    }
}
