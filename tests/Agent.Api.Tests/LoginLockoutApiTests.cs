using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace Agent.Api.Tests;

/// <summary>Its own API host, so the failed attempts here do not lock the login for other tests.</summary>
public sealed class LoginLockoutApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task FiveWrongPasswordsLockTheLoginEvenForTheRightPassword()
    {
        using var client = factory.CreateClient();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            await client.PostAsJsonAsync("/api/v1/auth/login", new { username = ApiFactory.TestUsername, password = "wrong-password" });
        }

        var locked = await client.PostAsJsonAsync("/api/v1/auth/login", new { username = ApiFactory.TestUsername, password = ApiFactory.TestPassword });

        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
    }
}
