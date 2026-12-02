using System.Text.Json.Nodes;

namespace Agent.Infrastructure.Voice;

/// <summary>
/// Reads text aloud through a Gemini Live session. Live sessions have much higher free-tier limits than the speech
/// model, so this is the default. The session is opened for one reply and closed when the reply's audio has ended.
/// </summary>
public sealed class LiveReadAloud(string apiKeyVariable, string model) : ISpeechEngine
{
    private const string Instruction =
        "You are a text-to-speech reader. Read the user's text aloud exactly as written. Add nothing, do not answer, do not greet.";

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);

    public async Task<(byte[] Pcm, int SampleRate)> SynthesizeAsync(string text, CancellationToken cancellationToken)
    {
        var apiKey = Environment.GetEnvironmentVariable(apiKeyVariable);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Speech is not configured.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Limit);
        var token = timeout.Token;

        await using var session = new GeminiLiveSession();
        await session.ConnectAsync(apiKey, model, Instruction, new JsonArray(), token).ConfigureAwait(false);
        await session.SendTextAsync(text, token).ConfigureAwait(false);

        using var audio = new MemoryStream();
        while (true)
        {
            var message = await session.ReceiveAsync(token).ConfigureAwait(false);
            if (message is null)
            {
                break;
            }

            if (message["error"] is not null)
            {
                throw new InvalidOperationException("The speech session failed.");
            }

            var content = message["serverContent"];
            if (content is null)
            {
                continue;
            }

            foreach (var part in content["modelTurn"]?["parts"]?.AsArray() ?? [])
            {
                var data = part?["inlineData"]?["data"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(data))
                {
                    var bytes = Convert.FromBase64String(data);
                    audio.Write(bytes, 0, bytes.Length);
                }
            }

            if (content["turnComplete"]?.GetValue<bool>() == true)
            {
                break;
            }
        }

        if (audio.Length == 0)
        {
            throw new InvalidOperationException("The speech session returned no audio.");
        }

        return (audio.ToArray(), GeminiSpeechClient.DefaultSampleRate);
    }
}
