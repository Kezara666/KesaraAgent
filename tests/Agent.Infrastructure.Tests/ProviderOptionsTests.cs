using Agent.Infrastructure.Llm;
using Xunit;

namespace Agent.Infrastructure.Tests;

public sealed class ProviderOptionsTests
{
    [Fact]
    public void FR41OpenAiCompatibleProviderWaitsSixtySecondsByDefault()
    {
        var options = new ProviderOptions { Id = "nim", Kind = "openai" };

        Assert.Equal(TimeSpan.FromSeconds(60), options.ResolveTimeout());
    }

    [Fact]
    public void FR41GradioProviderWaitsTenMinutesByDefault()
    {
        var options = new ProviderOptions { Id = "zerogpu", Kind = "gradio" };

        Assert.Equal(TimeSpan.FromMinutes(10), options.ResolveTimeout());
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("gradio")]
    public void FR41ConfiguredTimeoutReplacesTheDefault(string kind)
    {
        var options = new ProviderOptions { Id = "ollama", Kind = kind, TimeoutSeconds = 300 };

        Assert.Equal(TimeSpan.FromSeconds(300), options.ResolveTimeout());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void FR41TimeoutOfZeroOrLessFallsBackToTheDefault(int seconds)
    {
        var options = new ProviderOptions { Id = "ollama", Kind = "openai", TimeoutSeconds = seconds };

        Assert.Equal(TimeSpan.FromSeconds(60), options.ResolveTimeout());
    }
}
