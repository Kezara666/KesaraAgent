using System.Text.Json;
using System.Text.RegularExpressions;
using Agent.Core.Llm;

namespace Agent.Core.Agent;

/// <summary>
/// Helps small local models that call tools imperfectly (FR-4.3). Some write the call as text instead of a structured
/// tool call, as a <c>&lt;tool_call&gt;</c> block (the Hermes and Qwen format), a fenced JSON block, or a bare JSON
/// object. Others spell a tool name with the wrong case, with dashes, or with a "functions." prefix. A text call is
/// taken only when its name is a tool the agent offered, so ordinary JSON in an answer is never run by mistake.
/// </summary>
public static partial class ToolCallRepair
{
    private const string TextCallIdPrefix = "text-call-";

    /// <summary>
    /// Finds tool calls written as text in <paramref name="text"/>. Returns the calls and the text with them removed,
    /// or no calls when there are none for a known tool.
    /// </summary>
    public static (IReadOnlyList<ModelToolCall> Calls, string? Remaining) FromText(string? text, IReadOnlyCollection<string> toolNames)
    {
        ArgumentNullException.ThrowIfNull(toolNames);
        if (string.IsNullOrWhiteSpace(text))
        {
            return ([], text);
        }

        var calls = new List<ModelToolCall>();
        var remaining = text;

        foreach (var pattern in new[] { TaggedCall(), FencedCall() })
        {
            foreach (Match match in pattern.Matches(remaining))
            {
                if (TryParse(match.Groups["json"].Value, toolNames, calls.Count, out var call))
                {
                    calls.Add(call);
                }
            }

            if (calls.Count > 0)
            {
                remaining = pattern.Replace(remaining, string.Empty);
                break;
            }
        }

        // A reply that is nothing but one JSON object is a call when it names a known tool.
        if (calls.Count == 0)
        {
            var trimmed = remaining.Trim();
            if (trimmed.StartsWith('{') && trimmed.EndsWith('}') && TryParse(trimmed, toolNames, 0, out var call))
            {
                calls.Add(call);
                remaining = string.Empty;
            }
        }

        return calls.Count == 0 ? ([], text) : (calls, string.IsNullOrWhiteSpace(remaining) ? null : remaining.Trim());
    }

    /// <summary>
    /// The offered tool that <paramref name="name"/> means: an exact match, then a match that ignores case, dashes,
    /// spaces, and a "functions." or "tools." prefix. Null when nothing matches.
    /// </summary>
    public static string? ResolveName(string name, IReadOnlyCollection<string> toolNames)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(toolNames);
        if (toolNames.Contains(name))
        {
            return name;
        }

        var wanted = Normalize(name);
        return toolNames.FirstOrDefault(tool => Normalize(tool) == wanted);
    }

    /// <summary>The offered tool names closest to <paramref name="name"/>, for an error message that helps the model.</summary>
    public static IReadOnlyList<string> Suggest(string name, IReadOnlyCollection<string> toolNames, int count = 3)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(toolNames);
        var wanted = Normalize(name);
        return toolNames
            .Select(tool => (tool, distance: Distance(wanted, Normalize(tool))))
            .Where(pair => pair.distance <= Math.Max(3, wanted.Length / 2))
            .OrderBy(pair => pair.distance)
            .ThenBy(pair => pair.tool, StringComparer.Ordinal)
            .Take(count)
            .Select(pair => pair.tool)
            .ToList();
    }

    private static bool TryParse(
        string json,
        IReadOnlyCollection<string> toolNames,
        int index,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ModelToolCall? call)
    {
        call = null;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            // Some models wrap the call: {"function": {"name": ..., "arguments": ...}}.
            if (root.TryGetProperty("function", out var function) && function.ValueKind == JsonValueKind.Object)
            {
                root = function;
            }

            if (!root.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var name = ResolveName(nameElement.GetString() ?? string.Empty, toolNames);
            if (name is null)
            {
                return false;
            }

            var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
            if (FindArguments(root) is { } argumentsElement && !ReadArguments(argumentsElement, arguments))
            {
                return false;
            }

            call = new ModelToolCall(TextCallIdPrefix + (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), name, arguments);
            return true;
        }
    }

    private static JsonElement? FindArguments(JsonElement root)
    {
        foreach (var key in new[] { "arguments", "parameters", "args", "input" })
        {
            if (root.TryGetProperty(key, out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static bool ReadArguments(JsonElement element, Dictionary<string, string> arguments)
    {
        // Arguments sent as a JSON string holding an object are read as that object.
        if (element.ValueKind == JsonValueKind.String)
        {
            var inner = element.GetString();
            if (string.IsNullOrWhiteSpace(inner))
            {
                return true;
            }

            try
            {
                using var document = JsonDocument.Parse(inner);
                return ReadArguments(document.RootElement.Clone(), arguments);
            }
            catch (JsonException)
            {
                return false;
            }
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
        }

        foreach (var property in element.EnumerateObject())
        {
            arguments[property.Name] = property.Value.ValueKind == JsonValueKind.String
                ? property.Value.GetString() ?? string.Empty
                : property.Value.GetRawText();
        }

        return true;
    }

    private static string Normalize(string name)
    {
        var trimmed = name.Trim();
        foreach (var prefix in new[] { "functions.", "function.", "tools.", "tool." })
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[prefix.Length..];
                break;
            }
        }

        return trimmed.Replace('-', '_').Replace(' ', '_').ToLowerInvariant();
    }

    private static int Distance(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }

    [GeneratedRegex(@"<tool_call>\s*(?<json>\{.*?\})\s*</tool_call>", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TaggedCall();

    [GeneratedRegex(@"```(?:json|tool_call)?\s*(?<json>\{.*?\})\s*```", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex FencedCall();
}
