using System.Diagnostics;
using System.Security.Claims;
using Agent.Api.Auth;
using Agent.Core.Agent;
using Agent.Core.Approvals;
using Agent.Core.Governance;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Agent.Api.Endpoints;

public static class ApprovalEndpoints
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 200;

    public static IEndpointRouteBuilder MapApprovalEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/approvals")
            .WithTags("Approvals")
            .RequireAuthorization(ApiPolicies.Read);

        group.MapGet("/", ListAsync)
            .WithName("ListApprovals")
            .WithSummary("List approval requests, optionally filtered by status.");

        group.MapGet("/{id:guid}", GetAsync)
            .WithName("GetApproval")
            .WithSummary("Get one approval request and its outcome.");

        group.MapPost("/{id:guid}/approve", ApproveAsync)
            .RequireAuthorization(ApiPolicies.Admin)
            .WithName("ApproveRequest")
            .WithSummary("Approve a held action. It runs once, if it has not expired.");

        group.MapPost("/{id:guid}/reject", RejectAsync)
            .RequireAuthorization(ApiPolicies.Admin)
            .WithName("RejectRequest")
            .WithSummary("Reject a held action. It never runs.");

        return app;
    }

    private static async Task<Ok<IReadOnlyList<ApprovalResponse>>> ListAsync(
        [FromQuery] string? status,
        [FromQuery] int? limit,
        ClaimsPrincipal user,
        IApprovalStore store,
        CancellationToken cancellationToken)
    {
        ApprovalStatus? filter = Enum.TryParse<ApprovalStatus>(status, ignoreCase: true, out var parsed) ? parsed : null;
        var rows = await store.ListAsync(filter, Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit), cancellationToken)
            .ConfigureAwait(false);
        var details = CanDecide(user);
        return TypedResults.Ok<IReadOnlyList<ApprovalResponse>>(rows.Select(row => ApprovalResponse.From(row, details)).ToList());
    }

    private static async Task<Results<Ok<ApprovalResponse>, ProblemHttpResult>> GetAsync(
        Guid id,
        ClaimsPrincipal user,
        IApprovalStore store,
        CancellationToken cancellationToken)
    {
        var request = await store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        return request is null
            ? TypedResults.Problem(title: "Approval not found.", statusCode: StatusCodes.Status404NotFound)
            : TypedResults.Ok(ApprovalResponse.From(request, CanDecide(user)));
    }

    /// <summary>Only someone who can approve sees what a held agent call would write or run.</summary>
    private static bool CanDecide(ClaimsPrincipal user) =>
        user.HasClaim(ApiTokenAuthenticationHandler.ScopeClaimType, ApiScopes.Admin);

    private static Task<IResult> ApproveAsync(Guid id, HttpContext httpContext, ApprovalDecisionRouter router, CancellationToken cancellationToken) =>
        Decide(id, approve: true, httpContext, router, cancellationToken);

    private static Task<IResult> RejectAsync(Guid id, HttpContext httpContext, ApprovalDecisionRouter router, CancellationToken cancellationToken) =>
        Decide(id, approve: false, httpContext, router, cancellationToken);

    private static async Task<IResult> Decide(
        Guid id,
        bool approve,
        HttpContext httpContext,
        ApprovalDecisionRouter router,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await router.DecideAsync(
                    id,
                    approve,
                    httpContext.User.Identity?.Name ?? "anonymous",
                    Activity.Current?.TraceId.ToString(),
                    cancellationToken)
                .ConfigureAwait(false);
            return Results.Ok(ApprovalResponse.From(result, includeArguments: true));
        }
        catch (ApprovalNotFoundException)
        {
            return Results.Problem(title: "Approval not found.", statusCode: StatusCodes.Status404NotFound);
        }
        catch (ApprovalStateException exception)
        {
            return Results.Problem(title: "The approval cannot be decided.", detail: exception.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }
}

/// <summary>
/// Public view of an approval. The raw held payload is never returned, because it can contain command text. For an
/// agent tool call, a person who can approve also gets <paramref name="Arguments"/>: the path, content, or script the
/// call would use, each value shortened, so they can see what they are approving.
/// </summary>
public sealed record ApprovalResponse(
    Guid Id,
    string Kind,
    string Target,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? DecidedAt,
    string? ResultSummary,
    IReadOnlyDictionary<string, string>? Arguments = null)
{
    public static ApprovalResponse From(ApprovalRequest request, bool includeArguments = false) => new(
        request.Id,
        request.Kind,
        request.Target,
        request.Status.ToString(),
        request.CreatedAt,
        request.ExpiresAt,
        request.DecidedAt,
        request.ResultSummary,
        includeArguments ? HeldToolCallPreview.Arguments(request) : null);
}
