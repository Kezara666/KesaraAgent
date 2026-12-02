using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Agent.Api.Tests;

public sealed class ModelApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task ModelListShowsTheConfiguredModelsAndNoPickByDefault()
    {
        using var client = AuthorizedClient();
        await client.PutAsJsonAsync("/api/v1/models/selection", new { profileId = (string?)null });

        var response = await client.GetAsync("/api/v1/models");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, body.GetProperty("selected").ValueKind);
        Assert.Contains(body.GetProperty("models").EnumerateArray(), model => model.GetProperty("id").GetString() == "offline");
    }

    [Fact]
    public async Task PickingAModelIsRememberedAndAudited()
    {
        using var client = AuthorizedClient();

        var picked = await client.PutAsJsonAsync("/api/v1/models/selection", new { profileId = "offline" });
        var listed = await client.GetFromJsonAsync<JsonElement>("/api/v1/models");
        var audit = await client.GetFromJsonAsync<JsonElement>("/api/v1/audit?limit=50");
        await client.PutAsJsonAsync("/api/v1/models/selection", new { profileId = (string?)null });

        Assert.Equal(HttpStatusCode.OK, picked.StatusCode);
        Assert.Equal("offline", listed.GetProperty("selected").GetString());
        Assert.Contains(audit.EnumerateArray(), entry => entry.GetProperty("action").GetString() == "model.select");
    }

    [Fact]
    public async Task FR43EachModelShowsItsContextSizeAndTodaysUse()
    {
        using var client = AuthorizedClient();

        var body = await client.GetFromJsonAsync<JsonElement>("/api/v1/models");

        var offline = body.GetProperty("models").EnumerateArray().Single(model => model.GetProperty("id").GetString() == "offline");
        Assert.True(offline.GetProperty("contextTokens").GetInt32() > 0);
        Assert.True(offline.GetProperty("usedToday").GetInt64() >= 0);
        // The offline model has no daily limit, so its budget is null rather than a huge number.
        Assert.Equal(JsonValueKind.Null, offline.GetProperty("dailyTokenBudget").ValueKind);
    }

    [Fact]
    public async Task AnUnknownModelIsRefused()
    {
        using var client = AuthorizedClient();

        var response = await client.PutAsJsonAsync("/api/v1/models/selection", new { profileId = "no-such-model" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private HttpClient AuthorizedClient()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", ApiFactory.TestToken);
        return client;
    }
}
