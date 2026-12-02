using Agent.Core.Workspace;

namespace Agent.Core.Agent;

/// <summary>
/// What the model is told when a tool fails. The model needs the reason to correct its next call (a search text that
/// does not match, a file that does not exist), so messages the app writes itself are passed on. Messages that could
/// carry machine paths or other details are replaced by a generic text. The audit log still records the type only.
/// </summary>
public static class ToolErrorText
{
    private const int MaxMessageCharacters = 300;

    public static string For(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var reason = exception switch
        {
            FileNotFoundException or DirectoryNotFoundException =>
                "The file or folder does not exist. Call workspace_list to see which files exist.",
            UnauthorizedAccessException => "Access to that path is not allowed.",
            PatchException => exception.Message
                + " Call workspace_read to see the current text, then copy the exact lines into search.",
            ArgumentException or IOException or InvalidOperationException or NotSupportedException or TimeoutException
                or HttpRequestException when IsSafe(exception.Message) => exception.Message,
            _ => null,
        };

        return reason is null
            ? $"Error: the tool failed ({exception.GetType().Name})."
            : $"Error: {Shorten(reason)}";
    }

    // A message that names a full path (C:\..., \\server\..., /home/...) is not passed on.
    private static bool IsSafe(string message) =>
        !string.IsNullOrWhiteSpace(message)
        && !message.Contains(":\\", StringComparison.Ordinal)
        && !message.Contains("\\\\", StringComparison.Ordinal)
        && !message.Contains(" /", StringComparison.Ordinal)
        && !message.Contains("'/", StringComparison.Ordinal);

    private static string Shorten(string text) =>
        text.Length <= MaxMessageCharacters ? text : text[..MaxMessageCharacters] + "...";
}
