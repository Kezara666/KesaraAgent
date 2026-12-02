using System.Net;
using Agent.Infrastructure.Llm;
using Xunit;

namespace Agent.Infrastructure.Tests;

public sealed class OpenAiModelCatalogTests
{
    private const string KeyVariable = "AGENT_TEST_CATALOG_KEY";

    [Fact]
    public async Task ListsChatModelsAndLeavesOutEmbeddingsAndProvidersWithoutAKey()
    {
        var handler = new StubHandler(_ => Json("""{"data":[{"id":"vendor/chat-model"},{"id":"vendor/embed-text"},{"id":"vendor/rerank-x"}]}"""));
        var catalog = Build(handler, keys: new() { [KeyVariable] = "secret-value" }, providers: [Provider("nim", KeyVariable), Provider("nokey", "AGENT_TEST_MISSING_KEY")]);

        var models = await catalog.ListAsync(CancellationToken.None);

        var model = Assert.Single(models);
        Assert.Equal("nim", model.ProviderId);
        Assert.Equal("vendor/chat-model", model.ModelId);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task FR43AModelsContextWindowIsReadWhenTheListReportsIt()
    {
        var handler = new StubHandler(_ => Json("""
            {"data":[
              {"id":"router/long","context_length":1048576},
              {"id":"groq/fast","context_window":131072},
              {"id":"vllm/served","max_model_len":65536},
              {"id":"plain/unknown"}
            ]}
            """));
        var catalog = Build(handler, keys: new() { [KeyVariable] = "secret-value" }, providers: [Provider("openrouter", KeyVariable)]);

        var models = (await catalog.ListAsync(CancellationToken.None)).ToDictionary(model => model.ModelId, model => model.ContextTokens);

        Assert.Equal(1_048_576, models["router/long"]);
        Assert.Equal(131_072, models["groq/fast"]);
        Assert.Equal(65_536, models["vllm/served"]);
        Assert.Null(models["plain/unknown"]);
    }

    [Fact]
    public async Task LiveAudioAndTranslateModelsAreNotOfferedForChat()
    {
        var handler = new StubHandler(_ => Json("{\"data\":[{\"id\":\"models/gemini-flash-latest\"},{\"id\":\"models/gemini-3.8-live\"},{\"id\":\"models/gemini-2.5-flash-native-audio-dialog\"},{\"id\":\"models/gemini-3.5-live-translate\"}]}"));
        var catalog = Build(handler, keys: new() { [KeyVariable] = "secret-value" }, providers: [Provider("gemini", KeyVariable)]);

        var models = await catalog.ListAsync(CancellationToken.None);

        Assert.Equal("models/gemini-flash-latest", Assert.Single(models).ModelId);
    }

    [Fact]
    public async Task AProviderWithNoKeyVariableIsAskedWithoutCredentials()
    {
        var handler = new StubHandler(_ => Json("{\"data\":[{\"id\":\"local-model\"}]}"));
        var catalog = Build(handler, keys: new(), providers: [Provider("ollama", string.Empty)]);

        var models = await catalog.ListAsync(CancellationToken.None);

        Assert.Equal("local-model", Assert.Single(models).ModelId);
        Assert.Null(handler.LastAuthorization);
    }

    [Fact]
    public async Task TheKeyIsSentToTheProviderButNeverReturned()
    {
        var handler = new StubHandler(_ => Json("""{"data":[{"id":"vendor/chat-model"}]}"""));
        var catalog = Build(handler, keys: new() { [KeyVariable] = "secret-value" }, providers: [Provider("nim", KeyVariable)]);

        var models = await catalog.ListAsync(CancellationToken.None);

        Assert.Equal("Bearer secret-value", handler.LastAuthorization);
        Assert.DoesNotContain(models, model => model.Key.Contains("secret-value", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFailingProviderIsLeftOutWithoutAnError()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var catalog = Build(handler, keys: new() { [KeyVariable] = "secret-value" }, providers: [Provider("nim", KeyVariable)]);

        Assert.Empty(await catalog.ListAsync(CancellationToken.None));
    }

    [Fact]
    public async Task APartialResultIsNotCachedSoAFailedProviderIsAskedAgain()
    {
        var calls = 0;
        var handler = new StubHandler(_ =>
        {
            calls++;
            return calls == 1
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : Json("{\"data\":[{\"id\":\"vendor/chat-model\"}]}");
        });
        var catalog = Build(handler, keys: new() { [KeyVariable] = "secret-value" }, providers: [Provider("nim", KeyVariable)]);

        Assert.Empty(await catalog.ListAsync(CancellationToken.None));
        Assert.Single(await catalog.ListAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ResultsAreCachedBetweenCalls()
    {
        var handler = new StubHandler(_ => Json("""{"data":[{"id":"vendor/chat-model"}]}"""));
        var catalog = Build(handler, keys: new() { [KeyVariable] = "secret-value" }, providers: [Provider("nim", KeyVariable)]);

        await catalog.ListAsync(CancellationToken.None);
        await catalog.ListAsync(CancellationToken.None);

        Assert.Equal(1, handler.Requests);
    }

    private static OpenAiModelCatalog Build(StubHandler handler, Dictionary<string, string> keys, ProviderOptions[] providers) =>
        new(
            providers,
            _ => new HttpClient(handler) { BaseAddress = new Uri("https://example.test/v1/") },
            TimeProvider.System,
            name => keys.GetValueOrDefault(name));

    private static ProviderOptions Provider(string id, string keyVariable) => new()
    {
        Id = id,
        BaseUrl = "https://example.test/v1",
        ApiKeyVariable = keyVariable,
    };

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        public string? LastAuthorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            LastAuthorization = request.Headers.Authorization?.ToString();
            return Task.FromResult(respond(request));
        }
    }
}
