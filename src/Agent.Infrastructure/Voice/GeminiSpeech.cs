using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agent.Infrastructure.Voice;

/// <summary>
/// Turns text into speech with a Gemini text-to-speech model. The API key is sent only to Google, from the server.
/// </summary>
public sealed class GeminiSpeechClient(HttpClient http, string apiKeyVariable, string model, string voice) : ISpeechEngine
{
    public const int DefaultSampleRate = 24000;

    /// <summary>
    /// Shortens long text to fit the speech limit, cutting at the last sentence end (or space) so the speech does not stop mid-word.
    /// </summary>
    public static string PrepareForSpeech(string text, int maxCharacters)
    {
        var trimmed = text.Trim();
        if (trimmed.Length <= maxCharacters)
        {
            return trimmed;
        }

        var window = trimmed[..maxCharacters];
        var sentenceEnd = window.LastIndexOfAny(['.', '!', '?', '\n']);
        if (sentenceEnd > maxCharacters / 2)
        {
            return window[..(sentenceEnd + 1)].Trim();
        }

        var space = window.LastIndexOf(' ');
        return (space > 0 ? window[..space] : window).Trim();
    }

    /// <summary>The speech as 16-bit mono PCM, and its sample rate.</summary>
    public async Task<(byte[] Pcm, int SampleRate)> SynthesizeAsync(string text, CancellationToken cancellationToken)
    {
        var apiKey = Environment.GetEnvironmentVariable(apiKeyVariable);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Speech is not configured.");
        }

        var body = new JsonObject
        {
            ["contents"] = new JsonArray(new JsonObject
            {
                ["parts"] = new JsonArray(new JsonObject { ["text"] = text }),
            }),
            ["generationConfig"] = new JsonObject
            {
                ["responseModalities"] = new JsonArray("AUDIO"),
                ["speechConfig"] = new JsonObject
                {
                    ["voiceConfig"] = new JsonObject
                    {
                        ["prebuiltVoiceConfig"] = new JsonObject { ["voiceName"] = voice },
                    },
                },
            },
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, $"models/{model}:generateContent")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("x-goog-api-key", apiKey);

        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // The body can echo request details, so only the status code is reported.
            throw new InvalidOperationException($"The speech service returned HTTP {(int)response.StatusCode}.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

        var inline = document.RootElement
            .GetProperty("candidates")[0]
            .GetProperty("content")
            .GetProperty("parts")[0]
            .GetProperty("inlineData");

        var pcm = Convert.FromBase64String(inline.GetProperty("data").GetString() ?? string.Empty);
        var mime = inline.TryGetProperty("mimeType", out var mimeValue) ? mimeValue.GetString() ?? string.Empty : string.Empty;
        return (pcm, SampleRateFrom(mime));
    }

    /// <summary>Reads the rate from a mime type such as "audio/l16; rate=24000".</summary>
    public static int SampleRateFrom(string mimeType)
    {
        var marker = "rate=";
        var index = mimeType.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index >= 0 && int.TryParse(mimeType[(index + marker.Length)..].Split(';')[0].Trim(), out var rate) && rate > 0)
        {
            return rate;
        }

        return DefaultSampleRate;
    }
}

public static class WavFile
{
    /// <summary>Wraps 16-bit mono PCM in a WAV header, so a browser can play it directly.</summary>
    public static byte[] FromPcm16(byte[] pcm, int sampleRate)
    {
        const short channels = 1;
        const short bitsPerSample = 16;
        var byteRate = sampleRate * channels * bitsPerSample / 8;

        using var stream = new MemoryStream(44 + pcm.Length);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + pcm.Length);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write(channels);
        writer.Write(sampleRate);
        writer.Write(byteRate);
        writer.Write((short)(channels * bitsPerSample / 8));
        writer.Write(bitsPerSample);
        writer.Write("data"u8);
        writer.Write(pcm.Length);
        writer.Write(pcm);
        writer.Flush();
        return stream.ToArray();
    }
}

/// <summary>Turns text into 16-bit mono PCM and reports its sample rate. Implemented by the speech engines.</summary>
public interface ISpeechEngine
{
    Task<(byte[] Pcm, int SampleRate)> SynthesizeAsync(string text, CancellationToken cancellationToken);
}
