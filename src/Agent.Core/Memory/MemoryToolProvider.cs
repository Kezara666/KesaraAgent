using Agent.Core.ToolForge;
using Agent.Core.Workflows;

namespace Agent.Core.Memory;

/// <summary>
/// The <c>memory</c> tool (FR-11.1). Saving changes a file, so it is a Write: it is held for approval unless the
/// owner turned on Auto for the task, like every other change.
/// </summary>
public sealed class MemoryToolProvider(MemoryStore store) : IToolProvider
{
    public const string Name = "memory";

    private static readonly ToolDescriptor Tool = new(
        Name,
        SideEffect.Write,
        ["action", "target"],
        "Save lasting notes for future runs. action: add, patch, or remove. target: 'memory' for facts about the "
        + "environment and lessons learned, or 'user' for the person's preferences. content: the entry to add, or the "
        + "new text for patch. old_text: part of the entry to patch or remove. Keep entries short; never save secrets.",
        ["content", "old_text"]);

    public ToolDescriptor? Find(string name) => name == Name ? Tool : null;

    public IReadOnlyList<ToolDescriptor> List() => [Tool];

    public Task<string> InvokeAsync(string tool, IReadOnlyDictionary<string, string> inputs, string idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (tool != Name)
        {
            throw new InvalidOperationException("The tool is not available.");
        }

        var target = Input(inputs, "target").Trim().ToLowerInvariant();
        var content = Input(inputs, "content");
        var oldText = Input(inputs, "old_text");
        return Input(inputs, "action").Trim().ToLowerInvariant() switch
        {
            "add" => store.AddAsync(target, content, cancellationToken),
            "patch" or "replace" => store.PatchAsync(target, oldText, content, cancellationToken),
            "remove" or "delete" => store.RemoveAsync(target, oldText, cancellationToken),
            _ => throw new ArgumentException("action must be add, patch, or remove."),
        };
    }

    private static string Input(IReadOnlyDictionary<string, string> inputs, string key) =>
        inputs.TryGetValue(key, out var value) ? value : string.Empty;
}
