using Agent.Core.Ports;

namespace Agent.Core.Llm;

/// <summary>
/// Routes each call through configured profiles in order. A profile is skipped when it is disabled,
/// lacks a needed capability, cannot fit the prompt even after older tool output is shortened, or has spent its
/// daily budget. Rate limits and server errors
/// retry the same profile up to its limit, then the router moves on (FR-4.2). If nothing answers, the caller gets a
/// clear error. Plain completions and tool-enabled conversations share this one path.
/// </summary>
public sealed class LlmRouter(
    IReadOnlyList<ModelProfile> profiles,
    IEnumerable<IModelProvider> providers,
    IUsageLedger ledger,
    TimeProvider clock,
    IQuotaAlerts? alerts = null,
    TimeSpan? retryDelay = null,
    IModelSelection? selection = null,
    IModelCapabilities? capabilities = null,
    IReadOnlySet<string>? unmeteredProviders = null) : ILlmClient
{
    public const int MaxAttemptsLimit = 5;

    /// <summary>
    /// Profile id of the last-resort offline provider. It only reports that no model could answer, so an answer from it
    /// means the real work did not happen.
    /// </summary>
    public const string OfflineProfileId = "offline";

    /// <summary>Told to a picked model that cannot use tools, so it does not pretend to read or change files.</summary>
    public const string ChatOnlyNote =
        "This model cannot use tools in this conversation. Answer in plain text. Do not claim to read, search, create, edit, or run anything.";

    private readonly Dictionary<string, IModelProvider> providersById =
        providers.ToDictionary(provider => provider.ProviderId, StringComparer.Ordinal);

    private readonly TimeSpan retryBackoff = retryDelay ?? TimeSpan.FromMilliseconds(500);

    // Profile and day pairs that already raised a quota alert, so a person is told once per profile per day.
    private readonly HashSet<string> alertedToday = new(StringComparer.Ordinal);

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(request.Prompt);

        var turns = new[] { new ChatTurn("user", request.Prompt) };
        var (reply, profile, _, _, _, _, _) = await RouteAsync(turns, [], request.RequiresToolCalling, cancellationToken).ConfigureAwait(false);
        return new LlmResponse(reply.Text ?? string.Empty, profile.Id, profile.Model, reply.InputTokens + reply.OutputTokens);
    }

    public async Task<ModelAnswer> ChatAsync(IReadOnlyList<ChatTurn> turns, IReadOnlyList<ModelTool> tools, CancellationToken cancellationToken)
    {
        var (reply, profile, requested, chatOnly, trimmed, window, failures) = await RouteAsync(turns, tools, requiresToolCalling: tools.Count > 0, cancellationToken)
            .ConfigureAwait(false);
        return new ModelAnswer(
            reply.Text,
            reply.ToolCalls,
            reply.InputTokens,
            reply.OutputTokens,
            profile.Id,
            requested,
            chatOnly,
            reply.Reasoning,
            window,
            trimmed,
            reply.ContextInputTokens ?? reply.InputTokens,
            failures);
    }

    /// <summary>
    /// When the server reports the model's window, one part in this many is kept for the answer, because the prompt and
    /// the answer share it and a local model can think at length.
    /// </summary>
    public const int AnswerShareOfWindow = 4;

    // Real prompt tokens per estimated token, per profile, learned from what the provider reported. Code, paths, and
    // command output take more tokens per character than prose, so the estimate alone lets a prompt outgrow the window.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, double> tokensPerEstimate = new(StringComparer.Ordinal);

    /// <summary>The largest correction applied to the estimate, so one odd count cannot shrink every later prompt.</summary>
    public const double MaxTokensPerEstimate = 3.0;

    private void Calibrate(string profileId, ChatReply reply, IReadOnlyList<ChatTurn> sentTurns, IReadOnlyList<ModelTool> sentTools)
    {
        // A reply that took a second call has a different prompt, so its count says nothing about this estimate.
        if (reply.ContextInputTokens is not null || reply.InputTokens <= 0)
        {
            return;
        }

        var estimate = ToTokens(CountCharacters(sentTurns, sentTools));
        var ratio = Math.Clamp(reply.InputTokens / (double)estimate, 1.0, MaxTokensPerEstimate);
        tokensPerEstimate[profileId] = ratio;
    }

    private async Task<(ChatReply Reply, ModelProfile Profile, string? Requested, bool ChatOnly, bool Trimmed, int Window, IReadOnlyList<string> Failures)> RouteAsync(
        IReadOnlyList<ChatTurn> turns,
        IReadOnlyList<ModelTool> tools,
        bool requiresToolCalling,
        CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var attempts = new List<string>();

        var (ordered, requested) = await OrderedProfilesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var profile in ordered)
        {
            // Only the model the person picked may answer in chat-only mode. Automatic fallback still needs tool support.
            var chatOnly = requiresToolCalling && requested == profile.Id && !await SupportsToolsAsync(profile, cancellationToken).ConfigureAwait(false);
            if (!IsEligible(profile, requiresToolCalling && !chatOnly))
            {
                if (profile.Enabled)
                {
                    attempts.Add($"{profile.Id}:{ModelFailureText.NoTools}");
                }

                continue;
            }

            // A long agent run can outgrow the model's context. Older tool output is shortened first. The window the
            // server reports wins over the configured size, and part of it is kept for the answer, which shares it.
            var reported = capabilities is null
                ? null
                : await capabilities.ContextWindowAsync(profile.ProviderId, profile.Model, cancellationToken).ConfigureAwait(false);
            var window = reported ?? profile.ContextTokens;
            var promptBudget = reported is { } size ? size - (size / AnswerShareOfWindow) : profile.ContextTokens;
            var ratio = tokensPerEstimate.GetValueOrDefault(profile.Id, 1.0);
            var fitted = FitToContext(turns, chatOnly ? [] : tools, promptBudget, ratio);
            if (fitted is null)
            {
                attempts.Add($"{profile.Id}:{ModelFailureText.ContextTooLong}");
                continue;
            }

            if (!providersById.TryGetValue(profile.ProviderId, out var provider))
            {
                attempts.Add($"{profile.Id}:{ModelFailureText.NoProvider}");
                continue;
            }

            var used = await ledger.GetUsedAsync(profile.Id, today, cancellationToken).ConfigureAwait(false);
            if (used >= profile.DailyTokenBudget)
            {
                attempts.Add($"{profile.Id}:{ModelFailureText.BudgetExhausted}");
                continue;
            }

            var limit = Math.Clamp(profile.MaxAttempts, 1, MaxAttemptsLimit);
            for (var attempt = 1; attempt <= limit; attempt++)
            {
                try
                {
                    var sentTurns = chatOnly ? WithChatOnlyNote(fitted) : fitted;
                    IReadOnlyList<ModelTool> sentTools = chatOnly ? [] : tools;
                    var reply = await provider.ChatAsync(profile.Model, sentTurns, sentTools, cancellationToken).ConfigureAwait(false);

                    var tokens = reply.InputTokens + reply.OutputTokens;
                    await ledger.AddAsync(profile.Id, today, tokens, cancellationToken).ConfigureAwait(false);
                    await MaybeAlertAsync(profile, today, used + tokens, cancellationToken).ConfigureAwait(false);
                    Calibrate(profile.Id, reply, sentTurns, sentTools);

                    return (reply, profile, requested, chatOnly, !ReferenceEquals(fitted, turns), window, attempts);
                }
                catch (ProviderException exception) when (IsTransient(exception.Kind) && attempt < limit)
                {
                    // Throttling and server errors may clear on their own, so the same profile is tried again.
                    await Task.Delay(retryBackoff * attempt, cancellationToken).ConfigureAwait(false);
                }
                catch (ProviderException exception)
                {
                    // Record the kind only. The message may contain provider details.
                    attempts.Add($"{profile.Id}:{exception.Kind}");
                    break;
                }
            }
        }

        throw new LlmUnavailableException(attempts);
    }

    /// <summary>The picked profile goes first when there is one. The configured order follows, as the fallback.</summary>
    private async Task<(IReadOnlyList<ModelProfile> Ordered, string? Requested)> OrderedProfilesAsync(CancellationToken cancellationToken)
    {
        var preferred = selection is null ? null : await selection.GetAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(preferred))
        {
            return (profiles, null);
        }

        var chosen = profiles.FirstOrDefault(profile => profile.Id == preferred) ?? DiscoveredProfile(preferred);
        if (chosen is null)
        {
            return (profiles, preferred);
        }

        IReadOnlyList<ModelProfile> ordered = [chosen, .. profiles.Where(profile => profile.Id != preferred)];
        return (ordered, preferred);
    }

    /// <summary>A provider model picked from the catalog gets a temporary profile, when its provider is configured.</summary>
    private ModelProfile? DiscoveredProfile(string key)
    {
        if (!ModelKey.TryParse(key, out var providerId, out var modelId) || !providersById.ContainsKey(providerId))
        {
            return null;
        }

        return new ModelProfile(
            key,
            providerId,
            modelId,
            SupportsToolCalling: true,
            ContextTokens: ModelKey.ContextFor(providerId, profiles),
            // A provider with no key (a local server) costs nothing, so a model picked from it has no daily budget.
            DailyTokenBudget: unmeteredProviders?.Contains(providerId) == true ? long.MaxValue : ModelKey.DiscoveredDailyTokenBudget,
            Enabled: true);
    }

    private async Task<bool> SupportsToolsAsync(ModelProfile profile, CancellationToken cancellationToken)
    {
        if (!profile.SupportsToolCalling)
        {
            return false;
        }

        if (capabilities is null)
        {
            return true;
        }

        // Only the provider can say for sure. When it cannot, the configured setting stands.
        var answer = await capabilities.SupportsToolsAsync(profile.ProviderId, profile.Model, cancellationToken).ConfigureAwait(false);
        return answer ?? true;
    }

    private static IReadOnlyList<ChatTurn> WithChatOnlyNote(IReadOnlyList<ChatTurn> turns) =>
        [new ChatTurn("system", ChatOnlyNote), .. turns];

    private static bool IsTransient(ProviderFailureKind kind) =>
        kind is ProviderFailureKind.RateLimited or ProviderFailureKind.Unavailable;

    private async Task MaybeAlertAsync(ModelProfile profile, DateOnly today, long usedAfterCall, CancellationToken cancellationToken)
    {
        // An unlimited budget never alerts. The threshold is computed by division, so a large budget cannot overflow.
        if (alerts is null || profile.DailyTokenBudget <= 0 || profile.DailyTokenBudget == long.MaxValue
            || usedAfterCall < profile.DailyTokenBudget / 5 * 4)
        {
            return;
        }

        lock (alertedToday)
        {
            if (!alertedToday.Add($"{profile.Id}|{today:yyyy-MM-dd}"))
            {
                return;
            }
        }

        try
        {
            await alerts.RaiseAsync(profile.Id, usedAfterCall, profile.DailyTokenBudget, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // An alert that cannot be sent must never fail the answer the person is waiting for.
        }
    }

    private static bool IsEligible(ModelProfile profile, bool requiresToolCalling) =>
        profile.Enabled
        && (!requiresToolCalling || profile.SupportsToolCalling);

    /// <summary>Put in place of an older tool result that was removed so the conversation fits the model.</summary>
    public const string RemovedToolOutputNote =
        "[Earlier tool output removed to fit the model's context. Call the tool again if you need it.]";

    /// <summary>Rough estimate used only for context fitting. Providers report real counts after the call.</summary>
    public static int EstimateTokens(string text) => Math.Max(1, text.Length / 4);

    /// <summary>
    /// Returns the conversation unchanged when it fits <paramref name="contextTokens"/>. Otherwise the content of tool
    /// results is replaced with <see cref="RemovedToolOutputNote"/>, oldest first, until it fits. The newest round of
    /// tool results, the system prompt, and every user and assistant turn are kept, and each tool result keeps its
    /// call id, so the conversation stays valid. Returns null when even that is too long.
    /// </summary>
    public static IReadOnlyList<ChatTurn>? FitToContext(
        IReadOnlyList<ChatTurn> turns,
        IReadOnlyList<ModelTool> tools,
        int contextTokens,
        double tokensPerEstimate = 1.0)
    {
        // The estimate is scaled by what the model's real counts showed, so the comparison is in real tokens.
        var limit = (long)(contextTokens / Math.Max(1.0, tokensPerEstimate));
        var characters = CountCharacters(turns, tools);
        if (ToTokens(characters) <= limit)
        {
            return turns;
        }

        // Tool results after the last assistant turn answer the newest calls. The model needs those whole.
        var lastAssistant = -1;
        for (var index = turns.Count - 1; index >= 0; index--)
        {
            if (turns[index].Role == "assistant")
            {
                lastAssistant = index;
                break;
            }
        }

        var fitted = turns.ToList();
        for (var index = 0; index < lastAssistant; index++)
        {
            var content = fitted[index].Content;
            if (fitted[index].Role != "tool" || content is null || content.Length <= RemovedToolOutputNote.Length)
            {
                continue;
            }

            fitted[index] = fitted[index] with { Content = RemovedToolOutputNote };
            characters -= content.Length - RemovedToolOutputNote.Length;
            if (ToTokens(characters) <= limit)
            {
                return fitted;
            }
        }

        return null;
    }

    private static long CountCharacters(IReadOnlyList<ChatTurn> turns, IReadOnlyList<ModelTool> tools)
    {
        long characters = 0;
        foreach (var turn in turns)
        {
            characters += turn.Content?.Length ?? 0;
            foreach (var call in turn.ToolCalls ?? [])
            {
                characters += call.Name.Length + call.Arguments.Sum(pair => pair.Key.Length + pair.Value.Length);
            }
        }

        foreach (var tool in tools)
        {
            characters += tool.Name.Length + tool.Description.Length + tool.AllInputs.Sum(input => input.Length);
        }

        return characters;
    }

    private static long ToTokens(long characters) => Math.Max(1, characters / 4);
}
