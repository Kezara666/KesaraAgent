namespace Agent.Core.Skills;

/// <summary>A skill's name and the one-line description the model reads to decide whether to load it.</summary>
public sealed record SkillSummary(string Name, string Description);
