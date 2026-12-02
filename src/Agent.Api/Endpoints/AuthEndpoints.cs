using System.Security.Cryptography;
using System.Text;
using Agent.Api.Auth;
using Agent.Core.Security;

namespace Agent.Api.Endpoints;

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/auth").WithTags("Auth");

        group.MapPost("/login", LoginAsync)
            .AllowAnonymous()
            .WithName("Login")
            .WithSummary("Sign in with the username and password. Returns a session token that lasts 12 hours.");

        group.MapPost("/logout", LogoutAsync)
            .RequireAuthorization(ApiPolicies.Read)
            .WithName("Logout")
            .WithSummary("End the current session.");

        return app;
    }

    private const string LimiterKey = "owner-login";

    private static IResult LoginAsync(
        LoginRequest request,
        IConfiguration configuration,
        LoginSessions sessions,
        LoginAttemptLimiter limiter)
    {
        var configuredUser = configuration["Agent:Login:Username"];
        var configuredHash = configuration["Agent:Login:PasswordHash"];
        if (string.IsNullOrWhiteSpace(configuredUser) || string.IsNullOrWhiteSpace(configuredHash))
        {
            return Results.Problem(title: "Login is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (limiter.IsLocked(LimiterKey))
        {
            return Results.Problem(
                title: "Too many failed attempts. Wait a few minutes, then try again.",
                statusCode: StatusCodes.Status429TooManyRequests);
        }

        // Both checks always run, so the response time does not show which one was wrong.
        var username = request.Username?.Trim() ?? string.Empty;
        var userMatches = CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(username),
            Encoding.UTF8.GetBytes(configuredUser));
        var passwordMatches = PasswordHasher.Verify(request.Password ?? string.Empty, configuredHash);

        if (!(userMatches && passwordMatches))
        {
            limiter.RecordFailure(LimiterKey);
            return Results.Problem(title: "Wrong username or password.", statusCode: StatusCodes.Status401Unauthorized);
        }

        limiter.RecordSuccess(LimiterKey);
        var (token, expiresAt) = sessions.Create(configuredUser);
        return Results.Ok(new LoginResponse(token, expiresAt));
    }

    private static IResult LogoutAsync(HttpContext httpContext, LoginSessions sessions)
    {
        var header = httpContext.Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.Ordinal))
        {
            sessions.Remove(header["Bearer ".Length..].Trim());
        }

        return Results.NoContent();
    }
}

public sealed record LoginRequest(string? Username, string? Password);

public sealed record LoginResponse(string Token, DateTimeOffset ExpiresAt);
