using Agent.Core.ToolForge;
using Agent.Core.Workflows;

namespace Agent.Core.Skills;

/// <summary>
/// Skill tools (FR-11.2). <c>skills_list</c> and <c>skill_view</c> only read, so they run at once. <c>skill_manage</c>
/// changes files, so it is a Write and is held for approval unless Auto is on.
/// </summary>
public sealed class SkillToolProvider(SkillLibrary library) : IToolProvider
{
    public const string ListName = "skills_list";
    public const string ViewName = "skill_view";
    public const string ManageName = "skill_manage";

    private static readonly IReadOnlyList<ToolDescriptor> Tools =
    [
        new(ListName, SideEffect.ReadOnly, [], "List your saved skills (reusable procedures) with their descriptions."),
        new(
            ViewName,
            SideEffect.ReadOnly,
            ["name"],
            "Load a saved skill's steps before doing the task it covers. file (optional): a file inside the skill's folder, such as references/notes.md.",
            ["file"]),
        new(
            ManageName,
            SideEffect.Write,
            ["action", "name"],
            "Save a procedure that worked so you can reuse it. action: create, patch, or delete. name: lowercase with "
            + "dashes. For create: description (one line: when to use it) and content (the steps). For patch: old_text "
            + "(exact text to replace) and content (the new text).",
            ["description", "content", "old_text"]),
    ];

    public ToolDescriptor? Find(string name) => Tools.FirstOrDefault(tool => tool.Name == name);

    public IReadOnlyList<ToolDescriptor> List() => Tools;

    public async Task<string> InvokeAsync(string tool, IReadOnlyDictionary<string, string> inputs, string idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        switch (tool)
        {
            case ListName:
                {
                    var skills = await library.ListAsync(cancellationToken).ConfigureAwait(false);
                    return skills.Count == 0
                        ? "No skills are saved yet."
                        : string.Join('\n', skills.Select(skill => $"- {skill.Name}: {skill.Description}"));
                }

            case ViewName:
                return await library.ViewAsync(Input(inputs, "name"), Input(inputs, "file"), cancellationToken).ConfigureAwait(false);

            case ManageName:
                {
                    var name = Input(inputs, "name");
                    return Input(inputs, "action").Trim().ToLowerInvariant() switch
                    {
                        "create" => await library.CreateAsync(name, Input(inputs, "description"), Input(inputs, "content"), cancellationToken).ConfigureAwait(false),
                        "patch" or "edit" => await library.PatchAsync(name, Input(inputs, "old_text"), Input(inputs, "content"), cancellationToken).ConfigureAwait(false),
                        "delete" or "remove" => await library.DeleteAsync(name, cancellationToken).ConfigureAwait(false),
                        _ => throw new ArgumentException("action must be create, patch, or delete."),
                    };
                }

            default:
                throw new InvalidOperationException("The tool is not available.");
        }
    }

    private static string Input(IReadOnlyDictionary<string, string> inputs, string key) =>
        inputs.TryGetValue(key, out var value) ? value : string.Empty;
}
