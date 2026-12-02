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

    // How long a reported context window is reused. The server may reload a model with another size.
    private static readonly TimeSpan WindowCacheTime = TimeSpan.FromMinutes(1);

    // /api/ps names a loaded model in either field, depending on the Ollama version.
    private static readonly string[] NameFields = ["name", "model"];

    private readonly ConcurrentDictionary<string, bool> cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (int Tokens, long At)> windows = new(StringComparer.Ordinal);

    /// <summary>
    /// The window the server runs the model with. A loaded model's size comes from /api/ps ("context_length"). That is
    /// what Ollama actually uses, unlike the model's trained maximum in /api/show, which can be far larger. A model that is
    /// not loaded uses a "num_ctx" parameter from /api/show when it has one. Otherwise null.
    /// </summary>
    public async Task<int?> ContextWindowAsync(string providerId, string model, CancellationToken cancellationToken)
    {
        if (!string.Equals(providerId, ProviderId, StringComparison.Ordinal))
        {
            return null;
        }

        var key = $"{providerId}|{model}";
        if (windows.TryGetValue(key, out var known) && Environment.TickCount64 - known.At < WindowCacheTime.TotalMilliseconds)
        {
            return known.Tokens;
        }

        var provider = providers.FirstOrDefault(option => option.Id == providerId);
        if (provider is null)
        {
            return null;
        }

        try
        {
            using var http = httpFactory(provider);
            var tokens = await LoadedWindowAsync(http, model, cancellationToken).ConfigureAwait(false)
                ?? await ConfiguredWindowAsync(http, model, cancellationToken).ConfigureAwait(false);
            if (tokens is { } value)
            {
                windows[key] = (value, Environment.TickCount64);
            }

            return tokens;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<int?> LoadedWindowAsync(HttpClient http, string model, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(new Uri("api/ps", UriKind.Relative), cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var loaded in models.EnumerateArray())
        {
            var matches = NameFields.Any(field =>
                loaded.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() == model);
            if (matches && loaded.TryGetProperty("context_length", out var length) && length.TryGetInt32(out var tokens) && tokens > 0)
            {
                return tokens;
            }
        }

        return null;
    }

    private static async Task<int?> ConfiguredWindowAsync(HttpClient http, string model, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/show") { Content = JsonContent.Create(new { model }) };
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("parameters", out var parameters) || parameters.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var match = NumContext().Match(parameters.GetString() ?? string.Empty);
        return match.Success && int.TryParse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var tokens) && tokens > 0
            ? tokens
            : null;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"(?m)^\s*num_ctx\s+(\d+)")]
    private static partial System.Text.RegularExpressions.Regex NumContext();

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
