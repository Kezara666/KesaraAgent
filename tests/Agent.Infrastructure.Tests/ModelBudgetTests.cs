using Agent.Infrastructure.Llm;
using Xunit;

namespace Agent.Infrastructure.Tests;

public sealed class ModelBudgetTests
{
    private static readonly ProviderOptions[] Providers =
    [
        new() { Id = "ollama", BaseUrl = "http://localhost:11434/v1", ApiKeyVariable = string.Empty },
        new() { Id = "openrouter", BaseUrl = "https://openrouter.ai/api/v1", ApiKeyVariable = "OPENROUTER_API_KEY" },
    ];

    [Fact]
    public void FR42AProviderWithNoKeyIsUnlimitedAndAKeyedOneKeepsTheFreeTierBudget()
    {
        var profiles = ServiceCollectionExtensions.BuildProfiles(
            [
                new ModelProfileOptions { Id = "local", ProviderId = "ollama", Model = "m" },
                new ModelProfileOptions { Id = "hosted", ProviderId = "openrouter", Model = "m" },
            ],
            Providers);

        Assert.Equal(long.MaxValue, profiles.Single(profile => profile.Id == "local").DailyTokenBudget);
        Assert.Equal(ModelProfileOptions.HostedDailyTokenBudget, profiles.Single(profile => profile.Id == "hosted").DailyTokenBudget);
    }

    [Fact]
    public void FR42AConfiguredBudgetAlwaysWins()
    {
        var profiles = ServiceCollectionExtensions.BuildProfiles(
            [new ModelProfileOptions { Id = "local", ProviderId = "ollama", Model = "m", DailyTokenBudget = 5_000 }],
            Providers);

        Assert.Equal(5_000, profiles.Single(profile => profile.Id == "local").DailyTokenBudget);
    }
}
