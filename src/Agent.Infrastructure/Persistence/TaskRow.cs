namespace Agent.Infrastructure.Persistence;

/// <summary>Database shape of a task. Kept separate from the Core record so the schema can change independently.</summary>
public sealed class TaskRow
{
    public Guid Id { get; set; }

    public string Prompt { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;

    public string? IdempotencyKey { get; set; }

    public string? Result { get; set; }

    public string? Error { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? ConversationId { get; set; }

    public string? Model { get; set; }

    public string? ModelRequested { get; set; }

    public bool AutoApprove { get; set; }

    /// <summary>No longer used: every run is on the owner's computer. Kept so the table needs no migration.</summary>
    public bool RealMachine { get; set; }

    /// <summary>The agent's steps as JSON: a list of objects with kind and text.</summary>
    public string? Activity { get; set; }

    public long? ContextUsed { get; set; }

    public int? ContextLimit { get; set; }

    public bool ContextTrimmed { get; set; }
}
