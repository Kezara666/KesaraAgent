using System.Security.Claims;
using Agent.Api.Auth;
using Agent.Core.Tasks;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Agent.Api.Endpoints;

public static class TaskEndpoints
{
    private const int MaxIdempotencyKeyLength = 128;
    private const int DefaultListLimit = 50;
    private const int MaxListLimit = 200;

    public static IEndpointRouteBuilder MapTaskEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/tasks")
            .WithTags("Tasks")
            .RequireAuthorization(ApiPolicies.Read);

        group.MapPost("/", SubmitAsync)
            .RequireAuthorization(ApiPolicies.Act)
            .WithName("SubmitTask")
            .WithSummary("Submit a task. Send Idempotency-Key to make retries safe.");

        group.MapGet("/{id:guid}", GetAsync)
            .WithName("GetTask")
            .WithSummary("Get a task and its current status.");

        group.MapGet("/", ListAsync)
            .WithName("ListTasks")
            .WithSummary("List recent tasks, newest first.");

        return app;
    }

    private static async Task<IResult> SubmitAsync(
        SubmitTaskRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        ClaimsPrincipal user,
        TaskService service,
        CancellationToken cancellationToken)
    {
        if (idempotencyKey is { Length: > MaxIdempotencyKeyLength })
        {
            return Results.Problem(
                title: "Invalid Idempotency-Key",
                detail: $"Idempotency-Key must be {MaxIdempotencyKeyLength} characters or fewer.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        // Auto mode approves every change in advance, so only someone who could approve each change may turn it on.
        if (request.AutoApprove && !user.HasClaim(ApiTokenAuthenticationHandler.ScopeClaimType, ApiScopes.Admin))
        {
            return Results.Problem(
                title: "Auto mode not allowed",
                detail: "Auto mode needs the admin scope, because it approves changes without asking.",
                statusCode: StatusCodes.Status403Forbidden);
        }

        // Real-machine mode runs commands on this computer outside the sandbox, so it is for the owner only.
        if (request.RealMachine && !user.HasClaim(ApiTokenAuthenticationHandler.ScopeClaimType, ApiScopes.Admin))
        {
            return Results.Problem(
                title: "Real-machine mode not allowed",
                detail: "Real-machine mode needs the admin scope, because commands run on this computer outside the sandbox.",
                statusCode: StatusCodes.Status403Forbidden);
        }

        try
        {
            var result = await service.SubmitAsync(
                    request.Prompt ?? string.Empty,
                    idempotencyKey,
                    cancellationToken,
                    request.ConversationId,
                    request.AutoApprove,
                    request.RealMachine)
                .ConfigureAwait(false);
            var body = TaskResponse.From(result.Task);

            return result.Created
                ? Results.Accepted($"/api/v1/tasks/{body.Id}", body)
                : Results.Ok(body);
        }
        catch (ArgumentException exception)
        {
            return Results.Problem(
                title: "Invalid task",
                detail: exception.Message,
                statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static async Task<Results<Ok<TaskResponse>, ProblemHttpResult>> GetAsync(
        Guid id,
        TaskService service,
        CancellationToken cancellationToken)
    {
        var task = await service.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (task is null)
        {
            return TypedResults.Problem(
                title: "Task not found",
                statusCode: StatusCodes.Status404NotFound);
        }

        return TypedResults.Ok(TaskResponse.From(task));
    }

    private static async Task<Ok<IReadOnlyList<TaskResponse>>> ListAsync(
        TaskService service,
        CancellationToken cancellationToken,
        [FromQuery] int? limit = null)
    {
        var effective = Math.Clamp(limit ?? DefaultListLimit, 1, MaxListLimit);
        var tasks = await service.ListAsync(effective, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok<IReadOnlyList<TaskResponse>>(tasks.Select(TaskResponse.From).ToList());
    }
}

/// <summary>Request body for task submission.</summary>
/// <param name="Prompt">The request to run. Required, up to 4000 characters.</param>
/// <param name="ConversationId">Optional. Tasks with the same id share context. Omit for a standalone task.</param>
/// <param name="AutoApprove">Optional. True runs changes to files, scripts, and web fetches without asking. Needs the admin scope.</param>
/// <param name="RealMachine">Optional. True runs commands and scripts on this computer instead of the sandbox. Needs the admin scope.</param>
public sealed record SubmitTaskRequest(string? Prompt, Guid? ConversationId = null, bool AutoApprove = false, bool RealMachine = false);

/// <summary>
/// Public view of a task. Mirrors the Core record without exposing internal types. Activity is the agent's steps so far
/// (thinking, messages, and tool calls) and grows while the task runs. Context is how full the model's context was on
/// its latest call, or null before the first call.
/// </summary>
public sealed record TaskResponse(
    Guid Id,
    string Status,
    string Prompt,
    string? Result,
    string? Error,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    Guid? ConversationId = null,
    string? Model = null,
    string? ModelRequested = null,
    bool AutoApprove = false,
    bool RealMachine = false,
    IReadOnlyList<TaskStepResponse>? Activity = null,
    TaskContextResponse? Context = null)
{
    public static TaskResponse From(AgentTask task) => new(
        task.Id,
        task.Status.ToString(),
        task.Prompt,
        task.Result,
        task.Error,
        task.CreatedAt,
        task.UpdatedAt,
        task.ConversationId,
        task.Model,
        task.ModelRequested,
        task.AutoApprove,
        task.RealMachine,
        task.Activity?.Select(step => new TaskStepResponse(step.Kind, step.Text)).ToList(),
        task.Context is { } context ? new TaskContextResponse(context.Used, context.Limit, context.Trimmed) : null);
}

/// <summary>One step of a task: kind is thinking, message, or tool.</summary>
public sealed record TaskStepResponse(string Kind, string Text);

/// <summary>Context use on the latest model call. Limit is 0 when the model's context size is unknown.</summary>
public sealed record TaskContextResponse(long Used, int Limit, bool Trimmed);
