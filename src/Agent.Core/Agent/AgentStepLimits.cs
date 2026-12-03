namespace Agent.Core.Agent;

/// <summary>
/// How many model steps one agent run may take: <see cref="Approval"/> when changes wait for a person, and
/// <see cref="Auto"/> when Auto mode runs them at once. Values outside 1 to <see cref="Ceiling"/> are pulled into that
/// range, so a typo in configuration cannot stop the agent or let it run without end.
/// </summary>
public sealed record AgentStepLimits
{
    public const int Ceiling = 200;

    public static readonly AgentStepLimits Default = new();

    public AgentStepLimits(int approval = AgentLoop.MaxSteps, int auto = AgentLoop.AutoMaxSteps)
    {
        Approval = Math.Clamp(approval, 1, Ceiling);
        Auto = Math.Clamp(auto, 1, Ceiling);
    }

    public int Approval { get; }

    public int Auto { get; }

    /// <summary>Reads the limits from configuration values. An empty or unreadable value keeps its default.</summary>
    public static AgentStepLimits From(string? approval, string? auto) =>
        new(
            int.TryParse(approval, out var approvalSteps) ? approvalSteps : AgentLoop.MaxSteps,
            int.TryParse(auto, out var autoSteps) ? autoSteps : AgentLoop.AutoMaxSteps);
}
