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

    [Fact]
    public async Task FR43ALoadedModelsWindowComesFromTheRunningServerNotItsTrainedMaximum()
    {
        var handler = new RoutedHandler(new Dictionary<string, string>
        {
            ["api/ps"] = """{"models":[{"name":"other","context_length":4096},{"name":"spark","model":"spark","context_length":16384}]}""",
            ["api/show"] = """{"parameters":"stop \"x\"","model_info":{"spark.context_length":1048576}}""",
        });
        var capabilities = new OllamaModelCapabilities([Ollama()], _ => new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") });

        Assert.Equal(16384, await capabilities.ContextWindowAsync("ollama", "spark", CancellationToken.None));
    }

    [Fact]
    public async Task FR43AModelThatIsNotLoadedUsesItsNumCtxParameter()
    {
        var handler = new RoutedHandler(new Dictionary<string, string>
        {
            ["api/ps"] = """{"models":[]}""",
            ["api/show"] = """{"parameters":"stop \"x\"\nnum_ctx                        32768\ntemperature 0.6"}""",
        });
        var capabilities = new OllamaModelCapabilities([Ollama()], _ => new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") });

        Assert.Equal(32768, await capabilities.ContextWindowAsync("ollama", "spark", CancellationToken.None));
    }

    [Fact]
    public async Task FR43WhenTheServerCannotSayTheWindowIsUnknown()
    {
        var handler = new RoutedHandler(new Dictionary<string, string>
        {
            ["api/ps"] = """{"models":[]}""",
            ["api/show"] = """{"parameters":"stop \"x\""}""",
        });
        var capabilities = new OllamaModelCapabilities([Ollama()], _ => new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") });

        Assert.Null(await capabilities.ContextWindowAsync("ollama", "spark", CancellationToken.None));
        Assert.Null(await capabilities.ContextWindowAsync("nim", "spark", CancellationToken.None));
    }

    private sealed class RoutedHandler(Dictionary<string, string> bodies) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath.TrimStart('/') ?? string.Empty;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(bodies.GetValueOrDefault(path, "{}"), Encoding.UTF8, "application/json"),
            });
        }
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
