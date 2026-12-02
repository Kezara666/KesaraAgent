using Agent.Core.Llm;
using Agent.Infrastructure.Llm;
using Xunit;

namespace Agent.Infrastructure.Tests;

public sealed class ProviderModelCapabilitiesTests
{
    private static readonly IReadOnlyList<DiscoveredModel> Listed =
    [
        new("openrouter", "vendor/big-model", 262_144),
        new("gemini", "models/gemini-2.5-flash", 1_048_576),
        new("nim", "vendor/unknown-size"),
    ];

    [Fact]
    public async Task FR43AHostedModelsWindowComesFromItsProvidersList()
    {
        var capabilities = new ProviderModelCapabilities(new FakeOllama(null), new FakeCatalog(Listed));

        Assert.Equal(262_144, await capabilities.ContextWindowAsync("openrouter", "vendor/big-model", CancellationToken.None));
        // Gemini lists models with a "models/" prefix, while a profile usually leaves it out.
        Assert.Equal(1_048_576, await capabilities.ContextWindowAsync("gemini", "gemini-2.5-flash", CancellationToken.None));
    }

    [Fact]
    public async Task FR43WhenNothingReportsAWindowTheConfiguredSizeStands()
    {
        var capabilities = new ProviderModelCapabilities(new FakeOllama(null), new FakeCatalog(Listed));

        Assert.Null(await capabilities.ContextWindowAsync("nim", "vendor/unknown-size", CancellationToken.None));
        Assert.Null(await capabilities.ContextWindowAsync("nim", "not-listed", CancellationToken.None));
        // The same name from another provider does not count.
        Assert.Null(await capabilities.ContextWindowAsync("nim", "vendor/big-model", CancellationToken.None));
    }

    [Fact]
    public async Task FR43ARunningOllamaModelsWindowWins()
    {
        var catalog = new FakeCatalog([new DiscoveredModel("ollama", "spark", 1_000_000)]);
        var capabilities = new ProviderModelCapabilities(new FakeOllama(16_384), catalog);

        Assert.Equal(16_384, await capabilities.ContextWindowAsync("ollama", "spark", CancellationToken.None));
        Assert.Equal(0, catalog.Calls);
    }

    [Fact]
    public async Task FR43TheProvidersListIsNotAskedForAgainOnEveryCall()
    {
        var catalog = new FakeCatalog(Listed);
        var capabilities = new ProviderModelCapabilities(new FakeOllama(null), catalog);

        for (var call = 0; call < 5; call++)
        {
            await capabilities.ContextWindowAsync("openrouter", "vendor/big-model", CancellationToken.None);
        }

        Assert.Equal(1, catalog.Calls);
    }

    private sealed class FakeOllama(int? window) : IModelCapabilities
    {
        public Task<bool?> SupportsToolsAsync(string providerId, string model, CancellationToken cancellationToken) =>
            Task.FromResult<bool?>(null);

        public Task<int?> ContextWindowAsync(string providerId, string model, CancellationToken cancellationToken) =>
            Task.FromResult(window);
    }

    private sealed class FakeCatalog(IReadOnlyList<DiscoveredModel> models) : IModelCatalog
    {
        public int Calls { get; private set; }

        public Task<IReadOnlyList<DiscoveredModel>> ListAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(models);
        }
    }
}
