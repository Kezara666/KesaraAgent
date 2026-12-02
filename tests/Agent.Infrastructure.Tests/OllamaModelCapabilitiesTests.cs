using System.Net;
using System.Text;
using Agent.Infrastructure.Llm;
using Xunit;

namespace Agent.Infrastructure.Tests;

public sealed class OllamaModelCapabilitiesTests
{
    private static ProviderOptions Ollama() => new()
    {
        Id = "ollama",
        BaseUrl = "https://example.test/v1",
        ApiKeyVariable = string.Empty,
    };

    [Fact]
    public async Task AModelWithTheToolsCapabilitySupportsTools()
    {
        var handler = new StubHandler("{\"capabilities\":[\"completion\",\"tools\"]}");
        var capabilities = new OllamaModelCapabilities([Ollama()], _ => new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") });

        Assert.True(await capabilities.SupportsToolsAsync("ollama", "model-a", CancellationToken.None));
        Assert.Equal("https://example.test/api/show", handler.LastUrl);
    }

    [Fact]
    public async Task AModelWithoutTheToolsCapabilityDoesNotSupportTools()
    {
        var handler = new StubHandler("{\"capabilities\":[\"completion\"]}");
        var capabilities = new OllamaModelCapabilities([Ollama()], _ => new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") });

        Assert.False(await capabilities.SupportsToolsAsync("ollama", "wizard", CancellationToken.None));
    }

    [Fact]
    public async Task AServerThatReportsNoCapabilitiesLeavesTheSettingAlone()
    {
        var handler = new StubHandler("{\"modelfile\":\"...\"}");
        var capabilities = new OllamaModelCapabilities([Ollama()], _ => new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") });

        Assert.Null(await capabilities.SupportsToolsAsync("ollama", "model-a", CancellationToken.None));
    }

    [Fact]
    public async Task OtherProvidersAreNotAskedAndGetNoAnswer()
    {
        var handler = new StubHandler("{\"capabilities\":[\"completion\"]}");
        var capabilities = new OllamaModelCapabilities([Ollama()], _ => new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") });

        Assert.Null(await capabilities.SupportsToolsAsync("nim", "model-a", CancellationToken.None));
        Assert.Null(handler.LastUrl);
    }

    private sealed class StubHandler(string body) : HttpMessageHandler
    {
        public string? LastUrl { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUrl = request.RequestUri?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
