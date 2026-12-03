using System.Text;
using System.Text.RegularExpressions;
using Agent.Core.Workspace;

namespace Agent.Core.Skills;

/// <summary>
/// Skills: reusable procedures the agent writes down and loads when a task needs them (FR-11.2). Each skill is a
/// folder in the workspace, <c>.agent/skills/&lt;name&gt;/SKILL.md</c>, with a short front matter (name and description)
/// and the steps below it; the folder may hold more files the skill refers to. Only names and descriptions go into
/// every prompt. The full text is loaded on demand, so many skills cost little context.
/// </summary>
public sealed partial class SkillLibrary(IWorkspaceFileSystem workspace)
{
    public const string Root = ".agent/skills/";
    public const string SkillFileName = "SKILL.md";
    public const int MaxSkillCharacters = 20_000;
    public const int MaxDescriptionCharacters = 300;
    public const int MaxIndexCharacters = 3000;

    /// <summary>Every skill, by name, with its description. A skill whose file cannot be read is left out.</summary>
    public async Task<IReadOnlyList<SkillSummary>> ListAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<string> files;
        try
        {
            files = await workspace.ListTextFilesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var skills = new List<SkillSummary>();
        foreach (var file in files.Where(IsSkillFile).Order(StringComparer.Ordinal))
        {
            try
            {
                var text = await workspace.ReadTextAsync(file, cancellationToken).ConfigureAwait(false);
                var name = file[Root.Length..^(SkillFileName.Length + 1)];
                skills.Add(new SkillSummary(name, Describe(text)));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A skill that cannot be read is left out of the list.
            }
        }

        return skills;
    }

    /// <summary>The block for the system prompt: skill names and descriptions, or an empty string when there are none.</summary>
    public async Task<string> IndexAsync(CancellationToken cancellationToken)
    {
        var skills = await ListAsync(cancellationToken).ConfigureAwait(false);
        if (skills.Count == 0)
        {
            return string.Empty;
        }

        var text = new StringBuilder("Skills you saved earlier. Before a task that one fits, load it with skill_view:\n");
        foreach (var skill in skills)
        {
            var line = $"- {skill.Name}: {skill.Description}\n";
            if (text.Length + line.Length > MaxIndexCharacters)
            {
                text.Append("- (more skills: call skills_list)\n");
                break;
            }

            text.Append(line);
        }

        return text.ToString().TrimEnd();
    }

    /// <summary>The text of a skill, or of one file in its folder when <paramref name="file"/> is given.</summary>
    public Task<string> ViewAsync(string name, string? file, CancellationToken cancellationToken)
    {
        var folder = Folder(name);
        var path = string.IsNullOrWhiteSpace(file) ? folder + SkillFileName : folder + SafeRelative(file);
        return workspace.ReadTextAsync(path, cancellationToken);
    }

    /// <summary>Creates a new skill. Refuses a name that is taken.</summary>
    public async Task<string> CreateAsync(string name, string description, string body, CancellationToken cancellationToken)
    {
        var cleanDescription = Single(description, "description");
        if (cleanDescription.Length > MaxDescriptionCharacters)
        {
            throw new ArgumentException($"The description must be at most {MaxDescriptionCharacters} characters.");
        }

        var content = $"---\nname: {Name(name)}\ndescription: {cleanDescription}\n---\n\n{Body(body)}\n";
        Check(content);
        await workspace.CreateTextAsync(Folder(name) + SkillFileName, content, cancellationToken).ConfigureAwait(false);
        return $"Skill '{name}' saved. Load it later with skill_view.";
    }

    /// <summary>Replaces the one place in a skill that matches <paramref name="oldText"/>.</summary>
    public async Task<string> PatchAsync(string name, string oldText, string newText, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(oldText))
        {
            throw new ArgumentException("Give old_text: the exact text to replace.");
        }

        var path = Folder(name) + SkillFileName;
        var current = await workspace.ReadTextAsync(path, cancellationToken).ConfigureAwait(false);
        var first = current.IndexOf(oldText, StringComparison.Ordinal);
        if (first < 0)
        {
            throw new ArgumentException("old_text is not in the skill. Call skill_view to see its current text.");
        }

        if (current.IndexOf(oldText, first + oldText.Length, StringComparison.Ordinal) >= 0)
        {
            throw new ArgumentException("old_text appears more than once. Give a longer part of the text.");
        }

        var updated = string.Concat(current.AsSpan(0, first), newText ?? string.Empty, current.AsSpan(first + oldText.Length));
        Check(updated);
        await workspace.WriteTextAsync(path, updated, cancellationToken).ConfigureAwait(false);
        return $"Skill '{name}' updated.";
    }

    /// <summary>Deletes a skill's SKILL.md. Other files in its folder stay.</summary>
    public async Task<string> DeleteAsync(string name, CancellationToken cancellationToken)
    {
        await workspace.DeleteTextAsync(Folder(name) + SkillFileName, cancellationToken).ConfigureAwait(false);
        return $"Skill '{name}' deleted.";
    }

    private static bool IsSkillFile(string path) =>
        path.StartsWith(Root, StringComparison.Ordinal)
        && path.EndsWith("/" + SkillFileName, StringComparison.Ordinal)
        && path.Count(character => character == '/') == Root.Count(character => character == '/') + 1;

    private static string Describe(string text)
    {
        var match = DescriptionLine().Match(text);
        var description = match.Success ? match.Groups["value"].Value.Trim() : "(no description)";
        return description.Length <= MaxDescriptionCharacters ? description : description[..MaxDescriptionCharacters] + "…";
    }

    private static string Folder(string name) => Root + Name(name) + "/";

    private static string Name(string name)
    {
        var clean = name?.Trim() ?? string.Empty;
        return SkillName().IsMatch(clean)
            ? clean
            : throw new ArgumentException("A skill name uses lowercase letters, digits, and dashes, up to 64 characters, for example 'deploy-web'.");
    }

    private static string SafeRelative(string file)
    {
        var clean = file.Trim().Replace('\\', '/');
        if (clean.StartsWith('/') || clean.Split('/').Any(part => part is ".." or "." or ""))
        {
            throw new ArgumentException("file must be a path inside the skill's folder, for example 'references/api.md'.");
        }

        return clean;
    }

    private static string Single(string text, string input)
    {
        var clean = text?.Trim() ?? string.Empty;
        if (clean.Length == 0)
        {
            throw new ArgumentException($"Give {input}.");
        }

        return clean.ReplaceLineEndings(" ");
    }

    private static string Body(string body)
    {
        var clean = body?.Trim() ?? string.Empty;
        return clean.Length > 0 ? clean : throw new ArgumentException("Give content: the steps of the skill.");
    }

    private static void Check(string content)
    {
        if (content.Length > MaxSkillCharacters)
        {
            throw new ArgumentException($"A skill must be at most {MaxSkillCharacters:N0} characters. Move details into files under references/.");
        }
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,63}$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SkillName();

    [GeneratedRegex(@"(?m)^description:\s*(?<value>.+)$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex DescriptionLine();
}
