using Agent.Core.ToolForge;
using Agent.Core.Workflows;

namespace Agent.Core.Workspace;

/// <summary>
/// The workspace as tools: read a file, search files, and propose an edit. Reads run at once. An edit is a write, so the
/// agent holds it for approval before it reaches this provider (FR-3.1 to FR-3.5).
/// </summary>
public sealed class WorkspaceToolProvider(WorkspaceService workspace) : IToolProvider
{
    public const string ReadName = "workspace_read";
    public const string SearchName = "workspace_search";
    public const string EditName = "workspace_edit";
    public const string CreateName = "workspace_create";
    public const string ListName = "workspace_list";
    public const string DeleteName = "workspace_delete";
    public const string MoveName = "workspace_move";

    private const int MaxOutputCharacters = 8000;
    private const int MaxSearchHits = 20;
    private const int MaxSearchCount = WorkspaceService.MaxSearchResults;

    private static readonly IReadOnlyList<ToolDescriptor> Tools =
    [
        new(ListName, SideEffect.ReadOnly, [], "List the text files in the workspace, with their relative paths. Other file types are not listed; shell_run with ls shows every file. Use it before reading or editing a file you have not seen."),
        new(ReadName, SideEffect.ReadOnly, ["path"], "Read a text file in the workspace. Give its relative path. A long file is returned in parts: to read more, give offset (the first line to read, from 1) and optionally limit (how many lines).", ["offset", "limit"]),
        new(SearchName, SideEffect.ReadOnly, ["query"], "Find lines that contain the text in workspace files (not case sensitive). Returns file, line, and text, and when there are many matches, the count per file."),
        new(EditName, SideEffect.Write, ["path", "search", "replace"], "Replace one exact, unique piece of text in a workspace file."),
        new(CreateName, SideEffect.Write, ["path", "content"], "Create a new text file in the workspace. Never overwrites a file."),
        new(DeleteName, SideEffect.Write, ["path"], "Delete an existing file of any type in the workspace. A checkpoint is taken first."),
        new(MoveName, SideEffect.Write, ["from", "to"], "Move or rename a file of any type in the workspace. If to is a folder (for example docs/), the file goes into it with the same name. Never overwrites the destination. A checkpoint is taken first."),
    ];

    public ToolDescriptor? Find(string name) => Tools.FirstOrDefault(tool => tool.Name == name);

    public IReadOnlyList<ToolDescriptor> List() => Tools;

    public async Task<string> InvokeAsync(string tool, IReadOnlyDictionary<string, string> inputs, string idempotencyKey, CancellationToken cancellationToken)
    {
        switch (tool)
        {
            case ListName:
                {
                    var files = await workspace.ListFilesAsync(cancellationToken).ConfigureAwait(false);
                    return files.Count == 0 ? "The workspace has no text files." : Truncate(string.Join('\n', files));
                }

            case ReadName:
                {
                    var text = await workspace.ReadAsync(Required(inputs, "path"), cancellationToken).ConfigureAwait(false);
                    return Truncate(ReadPage(text, PositiveNumber(inputs, "offset") ?? 1, PositiveNumber(inputs, "limit")));
                }

            case SearchName:
                {
                    var hits = await workspace.SearchAsync(Required(inputs, "query"), MaxSearchCount, cancellationToken).ConfigureAwait(false);
                    return hits.Count == 0 ? "No matches." : Truncate(DescribeHits(hits));
                }

            case EditName:
                {
                    var result = await workspace.EditAsync(
                            Required(inputs, "path"),
                            Required(inputs, "search"),
                            inputs.TryGetValue("replace", out var replace) ? replace : string.Empty,
                            cancellationToken)
                        .ConfigureAwait(false);
                    return Truncate(result.Diff);
                }

            case CreateName:
                {
                    var created = await workspace.CreateAsync(
                            Required(inputs, "path"),
                            inputs.TryGetValue("content", out var content) ? content : string.Empty,
                            cancellationToken)
                        .ConfigureAwait(false);
                    return "Created " + created + ".";
                }

            case DeleteName:
                {
                    var checkpoint = await workspace.DeleteAsync(Required(inputs, "path"), cancellationToken).ConfigureAwait(false);
                    return "Deleted " + Required(inputs, "path") + "." + CheckpointNote(checkpoint);
                }

            case MoveName:
                {
                    var from = Required(inputs, "from");
                    var to = Required(inputs, "to");
                    var checkpoint = await workspace.MoveAsync(from, to, cancellationToken).ConfigureAwait(false);
                    return $"Moved {from} to {to}." + CheckpointNote(checkpoint);
                }

            default:
                throw new InvalidOperationException("The tool is not available.");
        }
    }

    private static string Required(IReadOnlyDictionary<string, string> inputs, string key) =>
        inputs.TryGetValue(key, out var value) && !string.IsNullOrEmpty(value)
            ? value
            : throw new ArgumentException($"Missing input: {key}.");

    /// <summary>
    /// Returns whole lines of a file, starting at <paramref name="offset"/>, until <paramref name="limit"/> lines or the
    /// output cap. When only part of the file is shown, a note says which lines and how to read the rest, so the model
    /// never mistakes a cut-off file for the whole one.
    /// </summary>
    public static string ReadPage(string text, int offset, int? limit)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = text.Split('\n');
        var total = text.EndsWith('\n') ? lines.Length - 1 : lines.Length;
        if (offset > Math.Max(total, 1))
        {
            return $"The file has {total} lines, so there is nothing at line {offset}.";
        }

        var builder = new System.Text.StringBuilder();
        var last = offset - 1;
        var end = limit is { } count ? Math.Min(total, offset - 1 + count) : total;
        for (var index = offset - 1; index < end; index++)
        {
            // Room is kept for the note, so the page plus the note stays under the output cap.
            if (builder.Length + lines[index].Length + 1 > MaxOutputCharacters - 200 && index > offset - 1)
            {
                break;
            }

            builder.Append(lines[index]).Append('\n');
            last = index + 1;
        }

        if (offset == 1 && last >= total)
        {
            return text;
        }

        var note = last < total
            ? $"[Lines {offset}-{last} of {total}. To read more, call workspace_read with offset {last + 1}.]"
            : $"[Lines {offset}-{last} of {total}. This is the end of the file.]";
        return note + "\n" + builder.ToString().TrimEnd('\n');
    }

    /// <summary>
    /// The first matches as file:line: text. When there are more, says so and counts the matches in every file, so a
    /// question such as "which files use this" is answered from the full result, not from the first lines alone.
    /// </summary>
    private static string DescribeHits(IReadOnlyList<SearchHit> hits)
    {
        var shown = string.Join('\n', hits.Take(MaxSearchHits).Select(hit => $"{hit.Path}:{hit.Line}: {hit.Text}"));
        if (hits.Count <= MaxSearchHits)
        {
            return shown;
        }

        var files = hits.GroupBy(hit => hit.Path, StringComparer.Ordinal).ToList();
        var total = hits.Count >= MaxSearchCount ? $"at least {hits.Count}" : hits.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return shown
            + $"\n[Showing {MaxSearchHits} of {total} matches. Matches in {files.Count} files:]\n"
            + string.Join('\n', files.Select(file => $"{file.Key} ({file.Count()})"));
    }

    private static int? PositiveNumber(IReadOnlyDictionary<string, string> inputs, string key)
    {
        if (!inputs.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return int.TryParse(raw.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) && value >= 1
            ? value
            : throw new ArgumentException($"The {key} must be a whole number of 1 or more.");
    }

    private static string CheckpointNote(string? checkpointId) =>
        checkpointId is null ? string.Empty : $" Checkpoint: {checkpointId}.";

    private static string Truncate(string text) =>
        text.Length <= MaxOutputCharacters ? text : text[..MaxOutputCharacters] + "\n[truncated]";
}
