using System.Net;
using Agent.Core.Llm;
using Agent.Infrastructure.Llm;
using Xunit;

namespace Agent.Infrastructure.Tests;

public sealed class OpenAiCompatibleNoKeyTests
{
    [Fact]
    public async Task AProviderWithNoKeyVariableSendsNoAuthorizationHeader()
    {
        var handler = new CapturingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/v1/") };
        var provider = new OpenAiCompatibleProvider("ollama", http, string.Empty);

        var reply = await provider.ChatAsync(
            "local-model",
            [new ChatTurn("user", "hi")],
            [],
            CancellationToken.None);

        Assert.Equal("hello", reply.Text);
        Assert.Null(handler.LastAuthorization);
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? LastAuthorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastAuthorization = request.Headers.Authorization?.ToString();
            const string body = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"hello\"}}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }
}
