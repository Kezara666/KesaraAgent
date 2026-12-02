using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Agent.Core.Llm;

namespace Agent.Infrastructure.Llm;

/// <summary>
/// Talks to a Gradio Space that exposes a /chat_tools endpoint (see ollama-tester/zerogpu-space). The Space returns the
/// model's answer and any tool calls as one JSON string. A Space that is private needs a read token, sent as a bearer
/// header. The key variable is optional: a public Space needs no key.
/// </summary>
public sealed class GradioChatProvider(string providerId, HttpClient http, string apiKeyVariable) : IModelProvider
{
    public const string ApiName = "chat_tools";
    public const int MaxNewTokens = 256;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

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
        var messages = JsonSerializer.Serialize(turns.Select(ToMessage).ToList(), Json);
        var toolList = JsonSerializer.Serialize(tools.Select(ToTool).ToList(), Json);
        var payload = JsonSerializer.Serialize(new { data = new object[] { messages, toolList, MaxNewTokens } }, Json);

        var eventId = await PostAsync(payload, cancellationToken).ConfigureAwait(false);
        var resultJson = await ReadResultAsync(eventId, cancellationToken).ConfigureAwait(false);
        return ParseReply(resultJson, turns, tools);
    }

    private async Task<string> PostAsync(string payload, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"gradio_api/call/{ApiName}")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        AddAuthorization(request);

        using var response = await Send(request, cancellationToken).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!document.RootElement.TryGetProperty("event_id", out var eventId) || eventId.ValueKind != JsonValueKind.String)
        {
            throw new ProviderException(ProviderFailureKind.Unavailable, "The Space did not start the request.");
        }

        return eventId.GetString()!;
    }

    private async Task<string> ReadResultAsync(string eventId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"gradio_api/call/{ApiName}/{eventId}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        AddAuthorization(request);

        using var response = await Send(request, cancellationToken).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);

        string? pendingEvent = null;
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                pendingEvent = line["event:".Length..].Trim();
                continue;
            }

            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var data = line["data:".Length..].Trim();
            if (pendingEvent == "error")
            {
                // The Space's own error text is not shown, because it can echo request details.
                throw new ProviderException(ProviderFailureKind.Unavailable, "The Space returned an error.");
            }

            if (pendingEvent == "complete")
            {
                using var outputs = JsonDocument.Parse(data);
                var first = outputs.RootElement[0];
                return first.GetString() ?? throw new ProviderException(ProviderFailureKind.Unavailable, "The Space returned no text.");
            }
        }

        throw new ProviderException(ProviderFailureKind.Unavailable, "The Space ended without a result.");
    }

    private async Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            // A sleeping Space can be slow to start. The router retries transient failures.
            throw new ProviderException(ProviderFailureKind.Unavailable, "The Space did not respond.");
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        response.Dispose();
        var kind = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound
            ? ProviderFailureKind.Rejected
            : ProviderFailureKind.Unavailable;
        throw new ProviderException(kind, $"The Space returned HTTP {(int)response.StatusCode}.");
    }

    private void AddAuthorization(HttpRequestMessage request)
    {
        var token = string.IsNullOrEmpty(apiKeyVariable) ? null : Environment.GetEnvironmentVariable(apiKeyVariable);
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Authorization = new("Bearer", token);
        }
    }

    private static object ToMessage(ChatTurn turn)
    {
        var message = new Dictionary<string, object?> { ["role"] = turn.Role, ["content"] = turn.Content ?? string.Empty };
        if (turn.ToolCallId is not null)
        {
            message["tool_call_id"] = turn.ToolCallId;
        }

        if (turn.ToolCalls is { Count: > 0 })
        {
            message["tool_calls"] = turn.ToolCalls.Select(call => new
            {
                id = call.Id,
                type = "function",
                function = new
                {
                    name = call.Name,
                    arguments = JsonSerializer.Serialize(call.Arguments, Json),
                },
            }).ToList();
        }

        return message;
    }

    private static object ToTool(ModelTool tool)
    {
        var properties = tool.RequiredInputs.ToDictionary(
            input => input,
            _ => (object)new { type = "string" },
            StringComparer.Ordinal);
        return new
        {
            type = "function",
            function = new
            {
                name = tool.Name,
                description = tool.Description,
                parameters = new { type = "object", properties, required = tool.RequiredInputs.ToList() },
            },
        };
    }

    private static ChatReply ParseReply(string resultJson, IReadOnlyList<ChatTurn> turns, IReadOnlyList<ModelTool> tools)
    {
        using var document = JsonDocument.Parse(resultJson);
        var root = document.RootElement;

        var content = root.TryGetProperty("content", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
        var calls = new List<ModelToolCall>();
        if (root.TryGetProperty("tool_calls", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var call in list.EnumerateArray())
            {
                var id = call.GetProperty("id").GetString() ?? string.Empty;
                var name = call.GetProperty("name").GetString() ?? string.Empty;
                var arguments = ParseArguments(call.GetProperty("arguments").GetString());
                calls.Add(new ModelToolCall(id, name, arguments));
            }
        }

        // The Space does not report token counts, so they are estimated the same way the router estimates them.
        var inputTokens = LlmRouter.EstimateTokens(string.Concat(turns.Select(turn => turn.Content ?? string.Empty)));
        var outputTokens = LlmRouter.EstimateTokens(content ?? string.Empty);
        return new ChatReply(content, calls, inputTokens, outputTokens);
    }

    private static Dictionary<string, string> ParseArguments(string? json)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json))
        {
            return values;
        }

        using var document = JsonDocument.Parse(json);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            values[property.Name] = property.Value.ValueKind == JsonValueKind.String
                ? property.Value.GetString() ?? string.Empty
                : property.Value.GetRawText();
        }

        return values;
    }
}
