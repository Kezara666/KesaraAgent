using System.Text.Json;
using Agent.Core.Approvals;

namespace Agent.Core.Agent;

/// <summary>
/// What an approver sees of a held agent tool call: the arguments it will run with, such as the file path and the
/// content to write. Each value is cut to a readable length. The approval itself still runs the full, unchanged call.
/// </summary>
public static class HeldToolCallPreview
{
    /// <summary>Longest value shown for one argument. Longer values end with a marker.</summary>
    public const int MaxValueCharacters = 4000;

    /// <summary>The held arguments, or null when the approval is not an agent tool call or its payload cannot be read.</summary>
    public static IReadOnlyDictionary<string, string>? Arguments(ApprovalRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Kind != AgentLoop.ApprovalKind)
        {
            return null;
        }

        try
        {
            var held = JsonSerializer.Deserialize<AgentLoop.HeldCall>(request.Payload);
            return held?.Arguments?.ToDictionary(pair => pair.Key, pair => Shorten(pair.Value), StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Shorten(string value) =>
        value.Length <= MaxValueCharacters ? value : value[..MaxValueCharacters] + "\n[shortened for display]";
}
