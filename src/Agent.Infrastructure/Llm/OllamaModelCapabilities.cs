using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Agent.Core.Llm;

namespace Agent.Infrastructure.Llm;

/// <summary>
/// Asks an Ollama server (provider id "ollama") whether a model has the "tools" capability, through its /api/show endpoint.
/// Other providers and servers that do not report capabilities return null, so the configured setting stands.
/// Only answers the server actually gave are cached.
/// </summary>
public sealed partial class OllamaModelCapabilities(
    IReadOnlyList<ProviderOptions> providers,
    Func<ProviderOptions, HttpClient> httpFactory) : IModelCapabilities
{
    public const string ProviderId = "ollama";

    private readonly ConcurrentDictionary<string, bool> cache = new(StringComparer.Ordinal);

    public async Task<bool?> SupportsToolsAsync(string providerId, string model, CancellationToken cancellationToken)
    {
        if (!string.Equals(providerId, ProviderId, StringComparison.Ordinal))
        {
            return null;
        }

        var key = $"{providerId}|{model}";
        if (cache.TryGetValue(key, out var known))
        {
            return known;
        }

        var provider = providers.FirstOrDefault(option => option.Id == providerId);
        if (provider is null)
        {
            return null;
        }

        try
        {
            using var http = httpFactory(provider);
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/show")
            {
                Content = JsonContent.Create(new { model }),
            };

            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!document.RootElement.TryGetProperty("capabilities", out var capabilities) || capabilities.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var supports = capabilities.EnumerateArray()
                .Any(item => item.ValueKind == JsonValueKind.String && item.GetString() == "tools");
            cache[key] = supports;
            return supports;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException)
        {
            // Unreachable or unexpected. The configured setting stands, and the details are not shown.
            return null;
        }
    }
}
