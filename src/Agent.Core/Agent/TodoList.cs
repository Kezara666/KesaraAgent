using System.Text;
using System.Text.RegularExpressions;

namespace Agent.Core.Agent;

/// <summary>
/// The <c>todo</c> tool (FR-11.3): a plan the agent keeps for one run, so a small model does not lose track of a
/// task with many steps. It lives only in the run, changes nothing outside it, and survives context compaction because
/// the compactor carries it word for word. Each call replaces the whole list. Items are lines such as "- [ ] write the
/// test", "- [>] fix the build" (in progress), or "- [x] read the file" (done).
/// </summary>
public sealed partial class TodoList
{
    public const string Name = "todo";
    public const int MaxItems = 30;
    public const int MaxItemCharacters = 200;

    public const string Description =
        "Keep a plan for a task with several steps. items: the whole list, one item per line, as '- [ ] step' (to do), "
        + "'- [>] step' (in progress), or '- [x] step' (done). Each call replaces the list. Call it without items to see the list.";

    private readonly List<(char State, string Text)> items = [];

    /// <summary>True when the list has at least one item.</summary>
    public bool HasItems => items.Count > 0;

    /// <summary>Replaces the list when <paramref name="text"/> is given, then returns the list as the model sees it.</summary>
    public string Update(string? text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            var parsed = new List<(char State, string Text)>();
            foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var match = Item().Match(line);
                var state = match.Success ? Normalize(match.Groups["state"].Value) : ' ';
                var itemText = (match.Success ? match.Groups["text"].Value : line.TrimStart('-', '*', ' ')).Trim();
                if (itemText.Length == 0)
                {
                    continue;
                }

                parsed.Add((state, itemText.Length <= MaxItemCharacters ? itemText : itemText[..MaxItemCharacters] + "…"));
                if (parsed.Count == MaxItems)
                {
                    break;
                }
            }

            items.Clear();
            items.AddRange(parsed);
        }

        return Render();
    }

    /// <summary>The list as text, with a count of what is done.</summary>
    public string Render()
    {
        if (items.Count == 0)
        {
            return "The todo list is empty.";
        }

        var done = items.Count(item => item.State == 'x');
        var text = new StringBuilder($"Todo ({done} of {items.Count} done):\n");
        foreach (var (state, itemText) in items)
        {
            text.Append("- [").Append(state).Append("] ").Append(itemText).Append('\n');
        }

        return text.ToString().TrimEnd();
    }

    private static char Normalize(string state) => state.Trim().ToLowerInvariant() switch
    {
        "x" => 'x',
        ">" or "~" or "-" => '>',
        _ => ' ',
    };

    [GeneratedRegex(@"^\s*(?:[-*]|\d+[.)])?\s*\[(?<state>[ xX>~-]?)\]\s*(?<text>.*)$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Item();
}
