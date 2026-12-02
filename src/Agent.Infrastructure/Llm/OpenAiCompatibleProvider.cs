using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agent.Core.Llm;

namespace Agent.Infrastructure.Llm;

/// <summary>
/// Adapter for any OpenAI-compatible chat endpoint (NVIDIA NIM, OpenRouter, Groq, Gemini's compatible endpoint).
/// The base URL and the name of the environment variable holding the key come from configuration.
/// The key is read at call time and never stored, logged, or returned. Tools are offered in the standard
/// <c>tools</c> format, and tool calls come back as <c>tool_calls</c>.
/// </summary>
public sealed class OpenAiCompatibleProvider(
    string providerId,
    HttpClient http,
    string apiKeyVariable,
    int maxOutputTokens = OpenAiCompatibleProvider.DefaultMaxOutputTokens) : IModelProvider
{
    /// <summary>
    /// Default upper bound on the answer length. Without one, some providers reserve credit for a very long answer and
    /// refuse the call (HTTP 402) when the account cannot cover that reservation. Local models that think before they
    /// answer need a higher bound, set per provider.
    /// </summary>
    public const int DefaultMaxOutputTokens = 2048;

    private readonly int maxTokens = maxOutputTokens > 0 ? maxOutputTokens : DefaultMaxOutputTokens;

    public string ProviderId { get; } = providerId;

    public async Task<ProviderReply> CompleteAsync(string model, string prompt, CancellationToken cancellationToken)
    {
        var reply = await ChatAsync(model, [new ChatTurn("user", prompt)], [], cancellationToken).ConfigureAwait(false);
        return new ProviderReply(reply.Text ?? string.Empty, reply.InputTokens, reply.OutputTokens);
    }

    public async Task<ChatReply> ChatAsync(
        string model,
        IReadOnlyList<ChatTurn> turns,
        IReadOnlyList<ModelTool> tools,
        CancellationToken cancellationToken)
    {
        // A provider with no key variable (for example a local or tunnelled Ollama server) is called without credentials.
        var apiKey = string.IsNullOrEmpty(apiKeyVariable) ? null : Environment.GetEnvironmentVariable(apiKeyVariable);
        if (!string.IsNullOrEmpty(apiKeyVariable) && string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ProviderException(ProviderFailureKind.Rejected, $"Environment variable {apiKeyVariable} is not set.");
        }

        var first = await SendAsync(model, turns, tools, apiKey, cancellationToken).ConfigureAwait(false);
        if (first.Reply is not null)
        {
            return first.Reply;
        }

        // A model that thinks until the answer limit returns no answer, or a tool call cut off mid-arguments. Ask once
        // more, with the end of its notes, to answer at once. Any other empty reply is a failure as before.
        if (!first.HitLimit)
        {
            throw new ProviderException(ProviderFailureKind.Unavailable, first.Problem);
        }

        var retryTurns = turns.ToList();
        if (!string.IsNullOrWhiteSpace(first.Reasoning))
        {
            retryTurns.Add(new ChatTurn("assistant", "My notes so far (cut off): …" + Tail(first.Reasoning, ReasoningCarryCharacters)));
        }

        retryTurns.Add(new ChatTurn("user", AnswerNowPrompt));
        var second = await SendAsync(model, retryTurns, tools, apiKey, cancellationToken).ConfigureAwait(false);
        if (second.Reply is null)
        {
            throw new ProviderException(ProviderFailureKind.Unavailable, first.Problem + " Asking for an answer at once did not help.");
        }

        var thinking = string.Join(
            "\n\n",
            new[]
            {
                string.IsNullOrWhiteSpace(first.Reasoning) ? null : "…" + Tail(first.Reasoning, ReasoningCarryCharacters),
                "[Thought until the answer limit without answering, so it was asked to answer at once.]",
                second.Reply.Reasoning,
            }.Where(part => part is not null));

        return second.Reply with
        {
            InputTokens = first.InputTokens + second.Reply.InputTokens,
            OutputTokens = first.OutputTokens + second.Reply.OutputTokens,
            Reasoning = thinking,
            ContextInputTokens = second.Reply.InputTokens,
        };
    }

    /// <summary>Sent after a reply that used the whole answer limit on thinking. Asks for a tool call or an answer now.</summary>
    public const string AnswerNowPrompt =
        "You used all your room thinking and gave no answer. Do not think at length now. "
        + "Reply at once: call one tool with short arguments, or give your final answer.";

    // How much of the cut-off thinking is passed back on the retry, so its progress is not lost.
    private const int ReasoningCarryCharacters = 1500;

    private static string Tail(string text, int length)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= length ? trimmed : trimmed[^length..];
    }

    /// <summary>
    /// One call. Reply is null when the model gave no usable answer; then Problem says why, and HitLimit says whether
    /// it stopped at the answer limit (or thought without answering), which is worth one retry.
    /// </summary>
    private sealed record Attempt(ChatReply? Reply, string Problem, bool HitLimit, string? Reasoning, long InputTokens, long OutputTokens);

    private async Task<Attempt> SendAsync(
        string model,
        IReadOnlyList<ChatTurn> turns,
        IReadOnlyList<ModelTool> tools,
        string? apiKey,
        CancellationToken cancellationToken)
    {
        var body = new WireRequest(
            model,
            turns.Select(ToWire).ToList(),
            tools.Count == 0 ? null : tools.Select(ToWireTool).ToList(),
            tools.Count == 0 ? null : "auto",
            maxTokens);

        using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions")
        {
            Content = JsonContent.Create(body),
        };
        if (apiKey is not null)
        {
            request.Headers.Authorization = new("Bearer", apiKey);
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            throw new ProviderException(ProviderFailureKind.Unavailable, exception.GetType().Name);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ProviderException(ProviderFailureKind.Unavailable, "Timed out.");
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new ProviderException(ProviderFailureKind.RateLimited, "Rate limited.");
            }

            if ((int)response.StatusCode >= 500)
            {
                throw new ProviderException(ProviderFailureKind.Unavailable, $"Server returned {(int)response.StatusCode}.");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new ProviderException(ProviderFailureKind.Rejected, $"Request rejected with {(int)response.StatusCode}.");
            }

            var payload = await response.Content.ReadFromJsonAsync<ChatResponse>(cancellationToken).ConfigureAwait(false)
                ?? throw new ProviderException(ProviderFailureKind.Unavailable, "Empty response.");

            var choice = payload.Choices.FirstOrDefault();
            var message = choice?.Message;
            var reasoning = message?.Reasoning ?? message?.ReasoningContent;
            reasoning = string.IsNullOrWhiteSpace(reasoning) ? null : reasoning.Trim();
            var text = message?.Content;
            var lastUser = turns.LastOrDefault(turn => turn.Role == "user")?.Content ?? string.Empty;
            var inputTokens = payload.Usage?.PromptTokens ?? EstimateTokens(lastUser);
            var outputTokens = payload.Usage?.CompletionTokens ?? EstimateTokens((text ?? string.Empty) + reasoning);
            var stoppedAtLimit = string.Equals(choice?.FinishReason, "length", StringComparison.Ordinal);

            List<ModelToolCall> calls;
            try
            {
                calls = (message?.ToolCalls ?? []).Select(ToModelCall).ToList();
            }
            catch (JsonException)
            {
                // A reply cut off at the output limit can end inside a tool call's arguments.
                return new Attempt(null, "Tool call arguments were not valid JSON.", HitLimit: true, reasoning, inputTokens, outputTokens);
            }

            if (string.IsNullOrEmpty(text) && calls.Count == 0)
            {
                return new Attempt(
                    null,
                    "Response had no text.",
                    HitLimit: stoppedAtLimit || reasoning is not null,
                    reasoning,
                    inputTokens,
                    outputTokens);
            }

            return new Attempt(
                new ChatReply(text, calls, inputTokens, outputTokens, reasoning),
                string.Empty,
                HitLimit: false,
                reasoning,
                inputTokens,
                outputTokens);
        }
    }

    private static WireMessage ToWire(ChatTurn turn) => new(
        turn.Role,
        turn.Content,
        turn.ToolCalls is null || turn.ToolCalls.Count == 0
            ? null
            : turn.ToolCalls.Select(call => new WireToolCall(
                call.Id,
                "function",
                new WireFunctionCall(call.Name, JsonSerializer.Serialize(call.Arguments)))).ToList(),
        turn.ToolCallId);

    private static WireTool ToWireTool(ModelTool tool)
    {
        var properties = tool.AllInputs.ToDictionary(
            input => input,
            _ => (object)new { type = "string" },
            StringComparer.Ordinal);
        return new WireTool(
            "function",
            new WireFunction(
                tool.Name,
                tool.Description,
                new WireParameters("object", properties, tool.RequiredInputs.ToList())));
    }

    private static ModelToolCall ToModelCall(ResponseToolCall call)
    {
        var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
        var raw = call.Function?.Arguments;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            using var document = JsonDocument.Parse(raw);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                arguments[property.Name] = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString() ?? string.Empty
                    : property.Value.GetRawText();
            }
        }

        return new ModelToolCall(call.Id ?? string.Empty, call.Function?.Name ?? string.Empty, arguments);
    }

    private static long EstimateTokens(string text) => LlmRouter.EstimateTokens(text);

    // Request shapes. OpenAI-compatible endpoints expect these lowercase field names. Without them the request is rejected.
    public sealed record WireRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("messages")] IReadOnlyList<WireMessage> Messages,
        [property: JsonPropertyName("tools"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<WireTool>? Tools,
        [property: JsonPropertyName("tool_choice"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ToolChoice,
        [property: JsonPropertyName("max_tokens")] int MaxTokens);

    public sealed record WireMessage(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string? Content,
        [property: JsonPropertyName("tool_calls"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<WireToolCall>? ToolCalls = null,
        [property: JsonPropertyName("tool_call_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ToolCallId = null);

    public sealed record WireToolCall(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("function")] WireFunctionCall Function);

    public sealed record WireFunctionCall(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("arguments")] string Arguments);

    public sealed record WireTool(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("function")] WireFunction Function);

    public sealed record WireFunction(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("description")] string Description,
        [property: JsonPropertyName("parameters")] WireParameters Parameters);

    public sealed record WireParameters(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("properties")] IReadOnlyDictionary<string, object> Properties,
        [property: JsonPropertyName("required")] IReadOnlyList<string> Required);

    // Response shapes.
    public sealed class ChatResponse
    {
        [JsonPropertyName("choices")]
        public List<Choice> Choices { get; init; } = [];

        [JsonPropertyName("usage")]
        public Usage? Usage { get; init; }
    }

    public sealed class Choice
    {
        [JsonPropertyName("message")]
        public ChoiceMessage? Message { get; init; }

        /// <summary>"length" when the reply stopped at the answer limit.</summary>
        [JsonPropertyName("finish_reason")]
        public string? FinishReason { get; init; }
    }

    public sealed class ChoiceMessage
    {
        [JsonPropertyName("content")]
        public string? Content { get; init; }

        [JsonPropertyName("tool_calls")]
        public List<ResponseToolCall>? ToolCalls { get; init; }

        /// <summary>The model's thinking. Ollama sends it as "reasoning"; some servers use "reasoning_content".</summary>
        [JsonPropertyName("reasoning")]
        public string? Reasoning { get; init; }

        [JsonPropertyName("reasoning_content")]
        public string? ReasoningContent { get; init; }
    }

    public sealed class ResponseToolCall
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("function")]
        public ResponseFunctionCall? Function { get; init; }
    }

    public sealed class ResponseFunctionCall
    {
        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("arguments")]
        public string? Arguments { get; init; }
    }

    public sealed class Usage
    {
        [JsonPropertyName("prompt_tokens")]
        public long PromptTokens { get; init; }

        [JsonPropertyName("completion_tokens")]
        public long CompletionTokens { get; init; }
    }
}
