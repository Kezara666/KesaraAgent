using System.Collections.Concurrent;
using System.Security.Cryptography;
using Agent.Core.Security;

namespace Agent.Api.Auth;

/// <summary>
/// Session tokens issued after a successful username and password login. Only a hash of each token is kept. A session
/// ends after <see cref="Lifetime"/>, or when the person signs out. Sessions are in memory, so a restart asks for a new login.
/// </summary>
public sealed class LoginSessions(TimeProvider clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(12);

    private readonly ConcurrentDictionary<string, (string User, DateTimeOffset Expires)> sessions = new(StringComparer.Ordinal);

    public (string Token, DateTimeOffset ExpiresAt) Create(string user)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
        var expires = clock.GetUtcNow() + Lifetime;
        sessions[ApiTokenService.Hash(token)] = (user, expires);
        return (token, expires);
    }

    /// <summary>The user a session token belongs to, or null when it is unknown or expired.</summary>
    public string? Find(string token)
    {
        var key = ApiTokenService.Hash(token);
        if (!sessions.TryGetValue(key, out var session))
        {
            return null;
        }

        if (clock.GetUtcNow() >= session.Expires)
        {
            sessions.TryRemove(key, out _);
            return null;
        }

        return session.User;
    }

    public void Remove(string token) => sessions.TryRemove(ApiTokenService.Hash(token), out _);
}
