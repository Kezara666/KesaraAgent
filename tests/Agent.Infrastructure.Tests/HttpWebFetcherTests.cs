using Agent.Infrastructure.Web;
using Xunit;

namespace Agent.Infrastructure.Tests;

public sealed class HttpWebFetcherTests
{
    [Theory]
    [InlineData("http://example.com/")]
    [InlineData("ftp://example.com/file.txt")]
    public async Task OnlyHttpsAddressesAreFetched(string url)
    {
        using var http = new HttpClient();
        var fetcher = new HttpWebFetcher(http);

        await Assert.ThrowsAsync<InvalidOperationException>(() => fetcher.FetchTextAsync(new Uri(url), CancellationToken.None));
    }

    [Theory]
    [InlineData("https://127.0.0.1/")]
    [InlineData("https://10.0.0.5/")]
    [InlineData("https://192.168.1.20/")]
    [InlineData("https://172.16.4.1/")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://[::1]/")]
    [InlineData("https://[fd00::1]/")]
    public async Task LocalAndPrivateAddressesAreRefused(string url)
    {
        using var http = new HttpClient();
        var fetcher = new HttpWebFetcher(http);

        await Assert.ThrowsAsync<InvalidOperationException>(() => fetcher.FetchTextAsync(new Uri(url), CancellationToken.None));
    }
}
