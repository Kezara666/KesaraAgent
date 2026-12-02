using System.Text.Json;
using Agent.Core.Llm;

namespace Agent.Infrastructure.Llm;

/// <summary>
/// Asks each configured OpenAI-compatible provider for its model list (GET /models). A provider is asked only when its
/// key variable is set, and a provider that fails is left out without its response being shown. Results are cached
/// for a few minutes, so opening the picker does not call the providers every time.
/// </summary>
public sealed partial class OpenAiModelCatalog(
    IReadOnlyList<ProviderOptions> providers,
    Func<ProviderOptions, HttpClient> httpFactory,
    TimeProvider clock,
    Func<string, string?>? environment = null) : IModelCatalog, IDisposable
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);

    private readonly Func<string, string?> readEnvironment = environment ?? Environment.GetEnvironmentVariable;
    private readonly SemaphoreSlim gate = new(1, 1);
    private IReadOnlyList<DiscoveredModel>? cached;
    private DateTimeOffset cachedAt;

    public async Task<IReadOnlyList<DiscoveredModel>> ListAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (cached is not null && clock.GetUtcNow() - cachedAt < CacheLifetime)
            {
                return cached;
            }

            var found = new List<DiscoveredModel>();
            var allSucceeded = true;
            foreach (var provider in providers)
            {
                // Gradio Spaces do not have a model list endpoint, so they are not asked.
                if (provider.Kind != "openai")
                {
                    continue;
                }

                // A provider without a key variable needs no key, so it is always asked.
                if (!string.IsNullOrEmpty(provider.ApiKeyVariable) && string.IsNullOrWhiteSpace(readEnvironment(provider.ApiKeyVariable)))
                {
                    continue;
                }

                var result = await FetchAsync(provider, cancellationToken).ConfigureAwait(false);
                allSucceeded &= result.Succeeded;
                found.AddRange(result.Models);
            }

            var list = found.OrderBy(model => model.ProviderId, StringComparer.Ordinal)
                .ThenBy(model => model.ModelId, StringComparer.Ordinal)
                .ToList();

            // A partial list is returned but not cached, so a provider that failed once is asked again next time.
            if (allSucceeded)
            {
                cached = list;
                cachedAt = clock.GetUtcNow();
            }

            return list;
        }
        finally
        {
            gate.Release();
        }
    }

    private static readonly FetchResult Failed = new([], Succeeded: false);

    private async Task<FetchResult> FetchAsync(ProviderOptions provider, CancellationToken cancellationToken)
    {
        try
        {
            using var http = httpFactory(provider);
            using var request = new HttpRequestMessage(HttpMethod.Get, "models");
            var key = string.IsNullOrEmpty(provider.ApiKeyVariable) ? null : readEnvironment(provider.ApiKeyVariable);
            if (key is not null)
            {
                request.Headers.Authorization = new("Bearer", key);
            }

            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return Failed;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

            var models = new List<DiscoveredModel>();
            if (document.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    if (item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                    {
                        var modelId = id.GetString();
                        if (!string.IsNullOrWhiteSpace(modelId) && IsChatModel(modelId))
                        {
                            models.Add(new DiscoveredModel(provider.Id, modelId, ContextWindow(item)));
                        }
                    }
                }
            }

            return new FetchResult(models, Succeeded: true);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException)
        {
            // Unreachable or malformed. The provider is left out, and its details are not shown.
            return Failed;
        }
    }

    // Names providers use for a model's context window in their model list: OpenRouter "context_length", Groq
    // "context_window", vLLM-based servers (some NIM endpoints) "max_model_len".
    private static readonly string[] ContextFields = ["context_length", "context_window", "max_model_len"];

    private static int? ContextWindow(JsonElement item)
    {
        foreach (var field in ContextFields)
        {
            if (item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt64(out var tokens) && tokens > 0)
            {
                return (int)Math.Min(tokens, int.MaxValue);
            }
        }

        return null;
    }

    /// <summary>
    /// Providers also list embedding, reranking, moderation, speech, and live or streaming audio models. Those cannot
    /// answer a chat, so they are hidden. The match is by name, so an unusual name may still slip through; a failed
    /// call falls back to the next model.
    /// </summary>
    private static bool IsChatModel(string modelId) =>
        !NonChatWords().IsMatch(modelId);

    // "live" only counts as a whole word, so names such as "delivery" are not hidden.
    [System.Text.RegularExpressions.GeneratedRegex(@"embed|rerank|reward|moderation|guard|whisper|tts|speech|transcri|image|stable-diffusion|vision-encoder|(^|[-_/.])live($|[-_/.])|native-audio|audio|translate|dialog|imagen|veo", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex NonChatWords();

    private sealed record FetchResult(IReadOnlyList<DiscoveredModel> Models, bool Succeeded);

    public void Dispose() => gate.Dispose();
}
