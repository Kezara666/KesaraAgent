using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agent.Api.Auth;
using Agent.Core.Audit;
using Agent.Core.ToolForge;
using Agent.Core.Workflows;
using Agent.Infrastructure.Voice;

namespace Agent.Api.Endpoints;

/// <summary>
/// The live voice WebSocket. The browser sends microphone audio, and this relays it to Gemini Live and sends the replies
/// back. Read-only workspace tools run during the conversation. Anything that changes data is refused in voice, so the
/// approval step in the chat still applies.
/// </summary>
public static class VoiceEndpoints
{
    public const string SystemPrompt =
        "You are the voice assistant of Kesara Agent, the owner's personal agent. Keep answers short and easy to hear. " +
        "You can list, read, and search the owner's workspace files with your tools. You cannot change files or run anything " +
        "by voice; if asked, say the person should make that request in the chat. Do not say which company or model made you.";

    private const int MaxToolOutputCharacters = 4000;
    private const int MaxAudioBase64Characters = 512 * 1024;

    public static IEndpointRouteBuilder MapVoiceEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/voice/live", LiveAsync)
            .AllowAnonymous()
            .WithName("LiveVoice")
            .WithSummary("Live voice conversation over WebSocket. The token is passed in the query string.");

        app.MapPost("/api/v1/speech", SpeakAsync)
            .RequireAuthorization(ApiPolicies.Read)
            .WithName("Speak")
            .WithSummary("Reads a reply aloud with a Google voice. Returns a WAV file.");
        return app;
    }

    public sealed record SpeechRequest(string? Text);

    private const int MaxSpeechCharacters = 2000;

    private static async Task<IResult> SpeakAsync(SpeechRequest request, ISpeechEngine speech, CancellationToken cancellationToken)
    {
        var text = GeminiSpeechClient.PrepareForSpeech(request.Text ?? string.Empty, MaxSpeechCharacters);
        if (text.Length == 0)
        {
            return Results.Problem(title: "There is no text to read.", statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            var (pcm, sampleRate) = await speech.SynthesizeAsync(text, cancellationToken).ConfigureAwait(false);
            return Results.File(WavFile.FromPcm16(pcm, sampleRate), "audio/wav");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The browser falls back to its own voice, so the reason is not shown.
            return Results.Problem(title: "Speech is not available right now.", statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static async Task LiveAsync(
        HttpContext context,
        LoginSessions sessions,
        IConfiguration configuration,
        IToolListing listing,
        IToolInvoker invoker,
        IAuditLog audit)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // A browser cannot set an Authorization header on a WebSocket, so the session token comes in the query string.
        var user = sessions.Find(context.Request.Query["token"].ToString());
        if (user is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var apiKey = Environment.GetEnvironmentVariable(configuration["Agent:Voice:ApiKeyVariable"] ?? "GEMINI_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        var model = configuration["Agent:Voice:Model"] ?? "gemini-3.1-flash-live-preview";
        using var browser = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        var cancellationToken = context.RequestAborted;
        using var toBrowser = new BrowserChannel(browser);

        await using var gemini = new GeminiLiveSession();
        try
        {
            await gemini.ConnectAsync(
                apiKey,
                model,
                SystemPrompt,
                GeminiLiveSession.BuildFunctionDeclarations(listing.List()),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await toBrowser.SendAsync(new { type = "error", message = "The live voice session could not start." }, cancellationToken).ConfigureAwait(false);
            await browser.CloseAsync(WebSocketCloseStatus.InternalServerError, "start failed", CancellationToken.None).ConfigureAwait(false);
            return;
        }

        await toBrowser.SendAsync(new { type = "ready" }, cancellationToken).ConfigureAwait(false);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var fromBrowser = PumpBrowserAsync(browser, gemini, linked.Token);
        var fromGemini = PumpGeminiAsync(gemini, toBrowser, user, listing, invoker, audit, linked.Token);
        await Task.WhenAny(fromBrowser, fromGemini).ConfigureAwait(false);
        await linked.CancelAsync().ConfigureAwait(false);

        if (browser.State == WebSocketState.Open)
        {
            await browser.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Microphone audio and text from the browser, sent on to Gemini.</summary>
    private static async Task PumpBrowserAsync(WebSocket browser, GeminiLiveSession gemini, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var text = await ReceiveTextAsync(browser, cancellationToken).ConfigureAwait(false);
            if (text is null)
            {
                return;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(text);
            }
            catch (JsonException)
            {
                continue;
            }

            using (document)
            {
                var root = document.RootElement;
                var type = root.TryGetProperty("type", out var typeValue) ? typeValue.GetString() : null;
                switch (type)
                {
                    case "audio":
                        var data = root.TryGetProperty("data", out var audio) ? audio.GetString() : null;
                        if (!string.IsNullOrEmpty(data) && data.Length <= MaxAudioBase64Characters)
                        {
                            await gemini.SendAudioAsync(data, cancellationToken).ConfigureAwait(false);
                        }

                        break;
                    case "text":
                        var message = root.TryGetProperty("text", out var textValue) ? textValue.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(message) && message.Length <= 4000)
                        {
                            await gemini.SendTextAsync(message, cancellationToken).ConfigureAwait(false);
                        }

                        break;
                    case "end":
                        return;
                }
            }
        }
    }

    /// <summary>Replies from Gemini: audio, transcripts, interruptions, and tool calls, which run here.</summary>
    private static async Task PumpGeminiAsync(
        GeminiLiveSession gemini,
        BrowserChannel toBrowser,
        string user,
        IToolListing listing,
        IToolInvoker invoker,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var message = await gemini.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            if (message is null)
            {
                await toBrowser.SendAsync(new { type = "error", message = "The live voice session ended. Start it again." }, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (message["error"] is not null)
            {
                await toBrowser.SendAsync(new { type = "error", message = "The live voice session hit an error. Start it again." }, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (message["goAway"] is not null)
            {
                await toBrowser.SendAsync(new { type = "error", message = "The live voice session is ending. Start it again." }, cancellationToken).ConfigureAwait(false);
                return;
            }

            var calls = message["toolCall"]?["functionCalls"]?.AsArray();
            if (calls is not null)
            {
                foreach (var call in calls)
                {
                    var id = call?["id"]?.GetValue<string>() ?? string.Empty;
                    var name = call?["name"]?.GetValue<string>() ?? string.Empty;
                    var output = await RunToolAsync(name, call?["args"] as JsonObject, user, listing, invoker, audit, cancellationToken).ConfigureAwait(false);
                    await gemini.SendToolResponseAsync(id, name, output, cancellationToken).ConfigureAwait(false);
                    await toBrowser.SendAsync(new { type = "tool", name, output = Shorten(output) }, cancellationToken).ConfigureAwait(false);
                }

                continue;
            }

            var content = message["serverContent"];
            if (content is null)
            {
                continue;
            }

            var parts = content["modelTurn"]?["parts"]?.AsArray();
            if (parts is not null)
            {
                foreach (var part in parts)
                {
                    var data = part?["inlineData"]?["data"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(data))
                    {
                        await toBrowser.SendAsync(new { type = "audio", data }, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            if (content["interrupted"]?.GetValue<bool>() == true)
            {
                await toBrowser.SendAsync(new { type = "interrupted" }, cancellationToken).ConfigureAwait(false);
            }

            var heard = content["inputTranscription"]?["text"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(heard))
            {
                await toBrowser.SendAsync(new { type = "transcript", role = "user", text = heard }, cancellationToken).ConfigureAwait(false);
            }

            var said = content["outputTranscription"]?["text"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(said))
            {
                await toBrowser.SendAsync(new { type = "transcript", role = "model", text = said }, cancellationToken).ConfigureAwait(false);
            }

            if (content["turnComplete"]?.GetValue<bool>() == true)
            {
                await toBrowser.SendAsync(new { type = "turnComplete" }, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<string> RunToolAsync(
        string name,
        JsonObject? args,
        string user,
        IToolListing listing,
        IToolInvoker invoker,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        var tool = listing.List().FirstOrDefault(candidate => candidate.Name == name);
        if (tool is null || tool.SideEffect != SideEffect.ReadOnly)
        {
            await AuditAsync(audit, user, name, "Refused", cancellationToken).ConfigureAwait(false);
            return "This cannot be done by voice. Ask in the chat so it can be approved there.";
        }

        var inputs = (args ?? new JsonObject()).ToDictionary(
            pair => pair.Key,
            pair => pair.Value is JsonValue value && value.TryGetValue<string>(out var text) ? text : pair.Value?.ToJsonString() ?? string.Empty,
            StringComparer.Ordinal);

        try
        {
            var output = await invoker.InvokeAsync(name, inputs, Guid.NewGuid().ToString("N"), cancellationToken).ConfigureAwait(false);
            await AuditAsync(audit, user, name, "Succeeded", cancellationToken).ConfigureAwait(false);
            return output;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await AuditAsync(audit, user, name, "Failed", cancellationToken).ConfigureAwait(false);
            return "The tool failed.";
        }
    }

    private static Task AuditAsync(IAuditLog audit, string user, string tool, string result, CancellationToken cancellationToken) =>
        audit.AppendAsync(
            new AuditEntry(
                Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                user,
                "voice.tool",
                tool,
                Tier: null,
                Result: result,
                TraceId: Activity.Current?.TraceId.ToString()),
            cancellationToken);

    private static string Shorten(string text) =>
        text.Length <= MaxToolOutputCharacters ? text : text[..MaxToolOutputCharacters] + "\n[truncated]";

    private static async Task<string?> ReceiveTextAsync(WebSocket socket, CancellationToken cancellationToken)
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
            if (message.Length > MaxAudioBase64Characters * 2)
            {
                return null;
            }

            if (result.EndOfMessage)
            {
                return Encoding.UTF8.GetString(message.ToArray());
            }
        }
    }

    /// <summary>Sends one message at a time to the browser, since several pumps can reply at once.</summary>
    private sealed class BrowserChannel(WebSocket socket) : IDisposable
    {
        private readonly SemaphoreSlim gate = new(1, 1);

        public void Dispose() => gate.Dispose();

        public async Task SendAsync(object message, CancellationToken cancellationToken)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (socket.State == WebSocketState.Open)
                {
                    await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                gate.Release();
            }
        }
    }
}
