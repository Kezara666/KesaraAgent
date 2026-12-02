namespace Agent.Infrastructure.Llm;

/// <summary>An OpenAI-compatible endpoint. The key is never stored here, only the name of the variable that holds it.</summary>
public sealed class ProviderOptions
{
    public string Id { get; set; } = string.Empty;

    public string BaseUrl { get; set; } = string.Empty;

    public string ApiKeyVariable { get; set; } = string.Empty;

    /// <summary>"openai" for OpenAI-compatible servers (the default), or "gradio" for a Gradio Space with a /chat_tools endpoint.</summary>
    public string Kind { get; set; } = "openai";

    /// <summary>
    /// Seconds to wait for one model call. Leave it unset to use the default for the kind. Local models that think
    /// before they answer often need several minutes.
    /// </summary>
    public int? TimeoutSeconds { get; set; }

    /// <summary>
    /// The most tokens one answer may use, thinking included. Leave it unset for the default of 2048. A thinking model
    /// that writes a whole file in one tool call needs more, or the call is cut off before it ends.
    /// </summary>
    public int? MaxOutputTokens { get; set; }

    /// <summary>
    /// The time limit for one call: <see cref="TimeoutSeconds"/> when it is above zero, otherwise 60 seconds for an
    /// OpenAI-compatible server, or 10 minutes for a Gradio Space, which can take minutes to wake up.
    /// </summary>
    public TimeSpan ResolveTimeout() =>
        TimeoutSeconds is > 0 ? TimeSpan.FromSeconds(TimeoutSeconds.Value)
        : Kind == "gradio" ? TimeSpan.FromMinutes(10)
        : TimeSpan.FromSeconds(60);
}
