using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Agent.Core.ToolForge;
using Agent.Core.Workflows;

namespace Agent.Infrastructure.Voice;

/// <summary>
/// One Gemini Live (BidiGenerateContent) session over WebSocket. Audio goes in as 16 kHz PCM and comes back as 24 kHz PCM.
/// The API key is sent only to Google, from the server. Browsers never see it.
/// </summary>
public sealed class GeminiLiveSession : IAsyncDisposable
{
    private const string Endpoint =
        "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";

    private const int MaxMessageBytes = 4 * 1024 * 1024;

    /// <summary>How long a pause must last before the person is treated as finished speaking.</summary>
    public const int SilenceDurationMs = 1500;

    private readonly ClientWebSocket socket = new();
    private readonly SemaphoreSlim sendGate = new(1, 1);

    public async Task ConnectAsync(string apiKey, string model, string systemPrompt, JsonArray functionDeclarations, CancellationToken cancellationToken)
    {
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        await socket.ConnectAsync(new Uri($"{Endpoint}?key={Uri.EscapeDataString(apiKey)}"), cancellationToken).ConfigureAwait(false);

        var setup = BuildSetup(model, systemPrompt, functionDeclarations);
        await SendAsync(setup, cancellationToken).ConfigureAwait(false);

        var reply = await ReceiveAsync(cancellationToken).ConfigureAwait(false);
        if (reply?["setupComplete"] is null)
        {
            // The reply can contain provider details, so only a generic message leaves this class.
            throw new InvalidOperationException("The live voice session could not start.");
        }
    }

    /// <summary>
    /// The first message of a session. Turn detection waits for a longer pause before it decides the person has finished,
    /// so a short breath between words does not end the turn early.
    /// </summary>
    public static JsonObject BuildSetup(string model, string systemPrompt, JsonArray functionDeclarations) => new()
    {
        ["setup"] = new JsonObject
        {
            ["model"] = model.StartsWith("models/", StringComparison.Ordinal) ? model : "models/" + model,
            ["generationConfig"] = new JsonObject
            {
                ["responseModalities"] = new JsonArray("AUDIO"),
                // Minimal thinking keeps the first spoken word fast. The voice is fixed so it does not change between sessions.
                ["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = "MINIMAL" },
                ["speechConfig"] = new JsonObject
                {
                    ["voiceConfig"] = new JsonObject
                    {
                        ["prebuiltVoiceConfig"] = new JsonObject { ["voiceName"] = "Zephyr" },
                    },
                },
            },
            // Without this, a long voice session ends. The sliding window drops the oldest context as the session grows.
            ["contextWindowCompression"] = new JsonObject
            {
                ["triggerTokens"] = 104857,
                ["slidingWindow"] = new JsonObject { ["targetTokens"] = 52428 },
            },
            ["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray(new JsonObject { ["text"] = systemPrompt }),
            },
            ["tools"] = new JsonArray(new JsonObject { ["functionDeclarations"] = functionDeclarations }),
            ["realtimeInputConfig"] = new JsonObject
            {
                ["automaticActivityDetection"] = new JsonObject
                {
                    ["startOfSpeechSensitivity"] = "START_SENSITIVITY_LOW",
                    ["endOfSpeechSensitivity"] = "END_SENSITIVITY_LOW",
                    ["silenceDurationMs"] = SilenceDurationMs,
                    ["prefixPaddingMs"] = 300,
                },
            },
            ["inputAudioTranscription"] = new JsonObject(),
            ["outputAudioTranscription"] = new JsonObject(),
        },
    };

    public Task SendAudioAsync(string base64Pcm, CancellationToken cancellationToken) =>
        SendAsync(new JsonObject
        {
            ["realtimeInput"] = new JsonObject
            {
                ["audio"] = new JsonObject { ["mimeType"] = "audio/pcm;rate=16000", ["data"] = base64Pcm },
            },
        }, cancellationToken);

    public Task SendTextAsync(string text, CancellationToken cancellationToken) =>
        SendAsync(new JsonObject
        {
            ["clientContent"] = new JsonObject
            {
                ["turns"] = new JsonArray(new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = new JsonArray(new JsonObject { ["text"] = text }),
                }),
                ["turnComplete"] = true,
            },
        }, cancellationToken);

    public Task SendToolResponseAsync(string id, string name, string output, CancellationToken cancellationToken) =>
        SendAsync(new JsonObject
        {
            ["toolResponse"] = new JsonObject
            {
                ["functionResponses"] = new JsonArray(new JsonObject
                {
                    ["id"] = id,
                    ["name"] = name,
                    ["response"] = new JsonObject { ["output"] = output },
                }),
            },
        }, cancellationToken);

    /// <summary>The next message from Google, or null when the connection has closed.</summary>
    public async Task<JsonNode?> ReceiveAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            message.Write(buffer, 0, result.Count);
            if (message.Length > MaxMessageBytes)
            {
                throw new InvalidOperationException("The live voice message was too large.");
            }

            if (result.EndOfMessage)
            {
                break;
            }
        }

        // Google sends JSON either as text or as binary frames.
        return JsonNode.Parse(message.ToArray());
    }

    /// <summary>
    /// The function declarations for the tools voice may use. Only read-only tools are offered, because a change in voice
    /// would skip the approval step that the chat has.
    /// </summary>
    public static JsonArray BuildFunctionDeclarations(IEnumerable<ToolDescriptor> tools)
    {
        var declarations = new JsonArray();
        foreach (var tool in tools.Where(tool => tool.SideEffect == SideEffect.ReadOnly))
        {
            var properties = new JsonObject();
            foreach (var input in tool.RequiredInputs.Concat(tool.OptionalInputs ?? []))
            {
                properties[input] = new JsonObject { ["type"] = "STRING", ["description"] = input };
            }

            declarations.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["parameters"] = new JsonObject
                {
                    ["type"] = "OBJECT",
                    ["properties"] = properties,
                    ["required"] = new JsonArray(tool.RequiredInputs.Select(input => (JsonNode)JsonValue.Create(input)!).ToArray()),
                },
            });
        }

        return declarations;
    }

    private async Task SendAsync(JsonObject message, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        await sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            sendGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (socket.State == WebSocketState.Open)
        {
            try
            {
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None).ConfigureAwait(false);
            }
            catch (WebSocketException)
            {
                // Already closed by the other side.
            }
        }

        socket.Dispose();
        sendGate.Dispose();
    }
}
