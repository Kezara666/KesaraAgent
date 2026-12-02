using System.Net;
using System.Text;
using Agent.Infrastructure.Voice;
using Xunit;

namespace Agent.Infrastructure.Tests;

public sealed class GeminiSpeechTests
{
    private const string KeyVariable = "AGENT_TEST_SPEECH_KEY";

    [Fact]
    public void AWavFileHasAValidHeaderForTheSampleRate()
    {
        var pcm = new byte[] { 1, 0, 2, 0 };

        var wav = WavFile.FromPcm16(pcm, 24000);

        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal(24000, BitConverter.ToInt32(wav, 24));
        Assert.Equal(16, BitConverter.ToInt16(wav, 34));
        Assert.Equal("data", Encoding.ASCII.GetString(wav, 36, 4));
        Assert.Equal(4, BitConverter.ToInt32(wav, 40));
        Assert.Equal(pcm, wav[44..]);
    }

    [Theory]
    [InlineData("audio/l16; rate=24000", 24000)]
    [InlineData("audio/L16;rate=16000", 16000)]
    [InlineData("audio/l16", 24000)]
    public void TheRateComesFromTheMimeType(string mime, int expected)
    {
        Assert.Equal(expected, GeminiSpeechClient.SampleRateFrom(mime));
    }

    [Fact]
    public async Task TheRequestAsksForAudioInTheChosenVoiceAndReturnsTheSpeech()
    {
        Environment.SetEnvironmentVariable(KeyVariable, "test-key");
        try
        {
            var pcm = new byte[] { 9, 8, 7, 6 };
            var handler = new SpeechHandler(Convert.ToBase64String(pcm), "audio/l16; rate=24000");
            var client = new GeminiSpeechClient(
                new HttpClient(handler) { BaseAddress = new Uri("https://example.test/v1beta/") },
                KeyVariable,
                "gemini-3.1-flash-tts-preview",
                "Zephyr");

            var (audio, rate) = await client.SynthesizeAsync("Hello there.", CancellationToken.None);

            Assert.Equal(pcm, audio);
            Assert.Equal(24000, rate);
            Assert.Contains("\"AUDIO\"", handler.Body, StringComparison.Ordinal);
            Assert.Contains("\"voiceName\":\"Zephyr\"", handler.Body, StringComparison.Ordinal);
            Assert.Equal("test-key", handler.ApiKeyHeader);
            Assert.Equal("models/gemini-3.1-flash-tts-preview:generateContent", handler.Path);
        }
        finally
        {
            Environment.SetEnvironmentVariable(KeyVariable, null);
        }
    }

    [Fact]
    public async Task AMissingKeyIsRefusedBeforeAnyCall()
    {
        Environment.SetEnvironmentVariable(KeyVariable, null);
        var client = new GeminiSpeechClient(new HttpClient(new SpeechHandler("", "")), KeyVariable, "m", "v");

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SynthesizeAsync("hi", CancellationToken.None));
    }

    private sealed class SpeechHandler(string base64Audio, string mime) : HttpMessageHandler
    {
        public string Body { get; private set; } = string.Empty;

        public string? ApiKeyHeader { get; private set; }

        public string Path { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            ApiKeyHeader = request.Headers.TryGetValues("x-goog-api-key", out var values) ? values.Single() : null;
            Path = request.RequestUri!.AbsolutePath.TrimStart('/').Replace("v1beta/", string.Empty, StringComparison.Ordinal);
            var reply = $"{{\"candidates\":[{{\"content\":{{\"parts\":[{{\"inlineData\":{{\"mimeType\":\"{mime}\",\"data\":\"{base64Audio}\"}}}}]}}}}]}}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(reply, Encoding.UTF8, "application/json"),
            };
        }
    }

    [Fact]
    public void ALongReplyIsShortenedAtASentenceEnd()
    {
        var text = string.Concat(Enumerable.Repeat("This is a sentence. ", 200));

        var prepared = GeminiSpeechClient.PrepareForSpeech(text, 2000);

        Assert.True(prepared.Length <= 2000);
        Assert.EndsWith(".", prepared, StringComparison.Ordinal);
    }

    [Fact]
    public void AShortReplyIsSentAsItIs()
    {
        Assert.Equal("Hello there.", GeminiSpeechClient.PrepareForSpeech("  Hello there.  ", 2000));
    }
}
