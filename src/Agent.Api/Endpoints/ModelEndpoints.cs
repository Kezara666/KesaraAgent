using System.Diagnostics;
using Agent.Api.Auth;
using Agent.Core.Audit;
using Agent.Core.Llm;

namespace Agent.Api.Endpoints;

public static class ModelEndpoints
{
    public static IEndpointRouteBuilder MapModelEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/models").WithTags("Models");

        group.MapGet("/", ListAsync)
            .RequireAuthorization(ApiPolicies.Read)
            .WithName("ListModels")
            .WithSummary("The configured models, and the one the person picked (null means automatic).");

        group.MapPut("/selection", SelectAsync)
            .RequireAuthorization(ApiPolicies.Act)
            .WithName("SelectModel")
            .WithSummary("Pick the model to try first. Send a null profileId to return to automatic. Other models remain as fallback.");

        return app;
    }

    private static async Task<IResult> ListAsync(
        IReadOnlyList<ModelProfile> profiles,
        IModelSelection selection,
        IModelCatalog catalog,
        IUsageLedger ledger,
        UnmeteredProviders unmetered,
        TimeProvider clock,
        IModelCapabilities capabilities,
        CancellationToken cancellationToken)
    {
        var selected = await selection.GetAsync(cancellationToken).ConfigureAwait(false);
        var discovered = await catalog.ListAsync(cancellationToken).ConfigureAwait(false);
        var usage = await UsageAsync(profiles, discovered, ledger, unmetered, clock, cancellationToken).ConfigureAwait(false);
        var windows = await WindowsAsync(profiles, capabilities, cancellationToken).ConfigureAwait(false);
        return Results.Ok(Describe(profiles, discovered, selected, usage, windows));
    }

    /// <summary>
    /// The context window of each configured profile, as the router will use it: what the provider reports (a running
    /// Ollama model, or a hosted model's entry in its provider's list), otherwise the configured size.
    /// </summary>
    private static async Task<Dictionary<string, int>> WindowsAsync(
        IReadOnlyList<ModelProfile> profiles,
        IModelCapabilities capabilities,
        CancellationToken cancellationToken)
    {
        var windows = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var profile in profiles)
        {
            var reported = await capabilities.ContextWindowAsync(profile.ProviderId, profile.Model, cancellationToken).ConfigureAwait(false);
            windows[profile.Id] = reported ?? profile.ContextTokens;
        }

        return windows;
    }

    private static async Task<IResult> SelectAsync(
        SelectModelRequest request,
        HttpContext httpContext,
        IReadOnlyList<ModelProfile> profiles,
        IModelSelection selection,
        IModelCatalog catalog,
        IUsageLedger ledger,
        UnmeteredProviders unmetered,
        TimeProvider clock,
        IModelCapabilities capabilities,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        var profileId = string.IsNullOrWhiteSpace(request.ProfileId) ? null : request.ProfileId.Trim();
        var discovered = await catalog.ListAsync(cancellationToken).ConfigureAwait(false);
        if (profileId is not null
            && !profiles.Any(profile => profile.Id == profileId && profile.Enabled)
            && !discovered.Any(model => model.Key == profileId))
        {
            return Results.Problem(title: "The model is not available.", statusCode: StatusCodes.Status400BadRequest);
        }

        await selection.SetAsync(profileId, cancellationToken).ConfigureAwait(false);
        await audit.AppendAsync(
                new AuditEntry(
                    Guid.NewGuid(),
                    DateTimeOffset.UtcNow,
                    httpContext.User.Identity?.Name ?? "anonymous",
                    "model.select",
                    profileId ?? "automatic",
                    Tier: null,
                    Result: "Succeeded",
                    TraceId: Activity.Current?.TraceId.ToString()),
                cancellationToken)
            .ConfigureAwait(false);

        var usage = await UsageAsync(profiles, discovered, ledger, unmetered, clock, cancellationToken).ConfigureAwait(false);
        var windows = await WindowsAsync(profiles, capabilities, cancellationToken).ConfigureAwait(false);
        return Results.Ok(Describe(profiles, discovered, profileId, usage, windows));
    }

    /// <summary>Tokens each model used today (UTC) and its daily budget. A null budget means there is no limit.</summary>
    private static async Task<Dictionary<string, (long Used, long? Budget)>> UsageAsync(
        IReadOnlyList<ModelProfile> profiles,
        IReadOnlyList<DiscoveredModel> discovered,
        IUsageLedger ledger,
        UnmeteredProviders unmetered,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var usage = new Dictionary<string, (long Used, long? Budget)>(StringComparer.Ordinal);
        foreach (var profile in profiles)
        {
            var used = await ledger.GetUsedAsync(profile.Id, today, cancellationToken).ConfigureAwait(false);
            usage[profile.Id] = (used, profile.DailyTokenBudget == long.MaxValue ? null : profile.DailyTokenBudget);
        }

        foreach (var model in discovered.Where(model => !usage.ContainsKey(model.Key)))
        {
            var used = await ledger.GetUsedAsync(model.Key, today, cancellationToken).ConfigureAwait(false);
            usage[model.Key] = (used, unmetered.Ids.Contains(model.ProviderId) ? null : ModelKey.DiscoveredDailyTokenBudget);
        }

        return usage;
    }

    /// <summary>
    /// Configured profiles first, then models the providers offer that are not already configured. The key is never
    /// included. A discovered model is shown with its provider and model name only.
    /// </summary>
    private static ModelListResponse Describe(
        IReadOnlyList<ModelProfile> profiles,
        IReadOnlyList<DiscoveredModel> discovered,
        string? selected,
        Dictionary<string, (long Used, long? Budget)> usage,
        Dictionary<string, int> windows)
    {
        var configured = profiles.Select(profile => new ModelResponse(
                profile.Id,
                profile.ProviderId,
                profile.Model,
                profile.Enabled,
                profile.SupportsToolCalling,
                windows.GetValueOrDefault(profile.Id, profile.ContextTokens),
                Configured: true,
                usage.GetValueOrDefault(profile.Id).Used,
                usage.GetValueOrDefault(profile.Id).Budget))
            .ToList();

        var covered = profiles.Select(profile => (profile.ProviderId, profile.Model)).ToHashSet();
        var available = discovered
            .Where(model => !covered.Contains((model.ProviderId, model.ModelId)))
            .Select(model => new ModelResponse(
                model.Key,
                model.ProviderId,
                model.ModelId,
                Enabled: true,
                SupportsToolCalling: null,
                ContextTokens: model.ContextTokens ?? ModelKey.ContextFor(model.ProviderId, profiles),
                Configured: false,
                usage.GetValueOrDefault(model.Key).Used,
                usage.GetValueOrDefault(model.Key).Budget))
            .ToList();

        return new ModelListResponse(selected, configured, available);
    }
}

public sealed record SelectModelRequest(string? ProfileId);

/// <summary>
/// One model. UsedToday is the tokens it used today (UTC), from what the provider reported. DailyTokenBudget is its
/// daily token budget, or null when it has no limit (a local model).
/// </summary>
public sealed record ModelResponse(
    string Id,
    string Provider,
    string Model,
    bool Enabled,
    bool? SupportsToolCalling,
    int ContextTokens,
    bool Configured,
    long UsedToday = 0,
    long? DailyTokenBudget = null);

/// <param name="Selected"></param>
/// <param name="Models">Configured profiles, in fallback order.</param>
/// <param name="Available">Models the providers offer that are not configured. Picking one uses a temporary profile.</param>
public sealed record ModelListResponse(
    string? Selected,
    IReadOnlyList<ModelResponse> Models,
    IReadOnlyList<ModelResponse> Available);
