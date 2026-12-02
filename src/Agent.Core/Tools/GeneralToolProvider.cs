using Agent.Core.Shell;
using Agent.Core.ToolForge;
using Agent.Core.Web;
using Agent.Core.Workflows;

namespace Agent.Core.Tools;

/// <summary>
/// General-purpose tools the agent can use beyond the workspace: the clock, reading a web page, and a
/// shell command. Reads run at once. Fetching a page sends a request outside the machine, so it is held for
/// approval (ExternalSend). A shell command runs in PowerShell on the owner's computer, in the workspace folder, and it
/// is held for approval (Write) unless the owner turned on Auto for the task.
/// </summary>
public sealed class GeneralToolProvider(IShellRunner shell, IWebFetcher web, TimeProvider clock) : IToolProvider
{
    public const string TimeName = "time_now";
    public const string WebFetchName = "web_fetch";
    public const string ShellName = "shell_run";

    private const int MaxOutputCharacters = 8000;
    private static readonly TimeSpan ShellTimeout = TimeSpan.FromMinutes(10);

    private static readonly IReadOnlyList<ToolDescriptor> Tools =
    [
        new(TimeName, SideEffect.ReadOnly, [], "Get the current date and time in UTC. Use it for anything that depends on today's date."),
        new(WebFetchName, SideEffect.ExternalSend, ["url"], "Fetch a public https web page and return its text. Local and private addresses are refused."),
        new(ShellName, SideEffect.Write, ["command"], "Run a PowerShell command on the person's Windows computer, in the workspace folder, with network access. Any command is allowed, including pipes and scripts."),
    ];

    public ToolDescriptor? Find(string name) => Tools.FirstOrDefault(tool => tool.Name == name);

    public IReadOnlyList<ToolDescriptor> List() => Tools;

    public async Task<string> InvokeAsync(string tool, IReadOnlyDictionary<string, string> inputs, string idempotencyKey, CancellationToken cancellationToken)
    {
        switch (tool)
        {
            case TimeName:
                return clock.GetUtcNow().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", System.Globalization.CultureInfo.InvariantCulture);

            case WebFetchName:
                {
                    var raw = Required(inputs, "url");
                    if (!Uri.TryCreate(raw, UriKind.Absolute, out var url))
                    {
                        throw new ArgumentException("The url is not a valid absolute address.");
                    }

                    return Truncate(await web.FetchTextAsync(url, cancellationToken).ConfigureAwait(false));
                }

            case ShellName:
                {
                    var command = Required(inputs, "command");
                    var result = await shell.RunAsync(
                            new ShellRequest(command, ShellKind.PowerShell, ShellTimeout),
                            cancellationToken)
                        .ConfigureAwait(false);

                    return Truncate(Describe(result));
                }

            default:
                throw new InvalidOperationException("The tool is not available.");
        }
    }

    private static string Describe(ShellResult result) =>
        (result.TimedOut
            ? "The command timed out."
            : $"Exit code {result.ExitCode}.\n{result.Stdout}{(string.IsNullOrEmpty(result.Stderr) ? string.Empty : "\nstderr: " + result.Stderr)}")
        .TrimEnd();

    private static string Required(IReadOnlyDictionary<string, string> inputs, string key) =>
        inputs.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException($"Missing input: {key}.");

    private static string Truncate(string text) =>
        text.Length <= MaxOutputCharacters ? text : text[..MaxOutputCharacters] + "\n[truncated]";
}
