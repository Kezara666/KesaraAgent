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
        CancellationToken cancellationToken)
    {
        var selected = await selection.GetAsync(cancellationToken).ConfigureAwait(false);
        var discovered = await catalog.ListAsync(cancellationToken).ConfigureAwait(false);
        return Results.Ok(Describe(profiles, discovered, selected));
    }

    private static async Task<IResult> SelectAsync(
        SelectModelRequest request,
        HttpContext httpContext,
        IReadOnlyList<ModelProfile> profiles,
        IModelSelection selection,
        IModelCatalog catalog,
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

        return Results.Ok(Describe(profiles, discovered, profileId));
    }

    /// <summary>
    /// Configured profiles first, then models the providers offer that are not already configured. The key is never
    /// included. A discovered model is shown with its provider and model name only.
    /// </summary>
    private static ModelListResponse Describe(
        IReadOnlyList<ModelProfile> profiles,
        IReadOnlyList<DiscoveredModel> discovered,
        string? selected)
    {
        var configured = profiles.Select(profile => new ModelResponse(
                profile.Id,
                profile.ProviderId,
                profile.Model,
                profile.Enabled,
                profile.SupportsToolCalling,
                profile.ContextTokens,
                Configured: true))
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
                ContextTokens: ModelKey.DiscoveredContextTokens,
                Configured: false))
            .ToList();

        return new ModelListResponse(selected, configured, available);
    }
}

public sealed record SelectModelRequest(string? ProfileId);

public sealed record ModelResponse(
    string Id,
    string Provider,
    string Model,
    bool Enabled,
    bool? SupportsToolCalling,
    int ContextTokens,
    bool Configured);

/// <param name="Selected"></param>
/// <param name="Models">Configured profiles, in fallback order.</param>
/// <param name="Available">Models the providers offer that are not configured. Picking one uses a temporary profile.</param>
public sealed record ModelListResponse(
    string? Selected,
    IReadOnlyList<ModelResponse> Models,
    IReadOnlyList<ModelResponse> Available);
