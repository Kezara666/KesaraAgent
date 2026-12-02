using Agent.Core.Security;
using Agent.Core.Tests.Fakes;
using Xunit;

namespace Agent.Core.Tests.Security;

public sealed class PasswordLoginTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 8, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ACorrectPasswordVerifiesAndAWrongOneDoesNot()
    {
        var stored = PasswordHasher.Hash("correct-horse-battery");

        Assert.True(PasswordHasher.Verify("correct-horse-battery", stored));
        Assert.False(PasswordHasher.Verify("correct-horse-batter", stored));
    }

    [Fact]
    public void TheSamePasswordGetsADifferentSaltEachTime()
    {
        Assert.NotEqual(PasswordHasher.Hash("same-password-here"), PasswordHasher.Hash("same-password-here"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("plain-text-not-a-hash")]
    [InlineData("pbkdf2-sha256$abc$x$y")]
    public void AMissingOrMalformedHashNeverVerifies(string? stored)
    {
        Assert.False(PasswordHasher.Verify("anything", stored));
    }

    [Fact]
    public void FiveFailuresLockTheLoginForFifteenMinutes()
    {
        var clock = new FakeClock(Start);
        var limiter = new LoginAttemptLimiter(clock);

        for (var attempt = 0; attempt < LoginAttemptLimiter.MaxFailures - 1; attempt++)
        {
            limiter.RecordFailure("owner");
        }
        Assert.False(limiter.IsLocked("owner"));

        limiter.RecordFailure("owner");
        Assert.True(limiter.IsLocked("owner"));

        clock.Advance(TimeSpan.FromMinutes(14));
        Assert.True(limiter.IsLocked("owner"));

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.False(limiter.IsLocked("owner"));
    }

    [Fact]
    public void ASuccessfulLoginClearsTheFailureCount()
    {
        var limiter = new LoginAttemptLimiter(new FakeClock(Start));
        for (var attempt = 0; attempt < LoginAttemptLimiter.MaxFailures - 1; attempt++)
        {
            limiter.RecordFailure("owner");
        }

        limiter.RecordSuccess("owner");
        limiter.RecordFailure("owner");

        Assert.False(limiter.IsLocked("owner"));
    }
}
