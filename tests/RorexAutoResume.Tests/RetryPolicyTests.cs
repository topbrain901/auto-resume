using RorexAutoResume.Core.Retry;

namespace RorexAutoResume.Tests;

public sealed class RetryPolicyTests
{
    [Fact]
    public void GetDelay_AppliesExponentialBackoffDeterministicJitterAndCap()
    {
        var policy = Policy(maximumAttempts: 10, jitterRatio: 0.25);

        Assert.Equal(TimeSpan.FromMilliseconds(750), policy.GetDelay(0, jitterSample: 0));
        Assert.Equal(TimeSpan.FromSeconds(1), policy.GetDelay(0, jitterSample: 0.5));
        Assert.Equal(TimeSpan.FromMilliseconds(1250), policy.GetDelay(0, jitterSample: 1));
        Assert.Equal(TimeSpan.FromSeconds(4), policy.GetDelay(2, jitterSample: 0.5));
        Assert.Equal(TimeSpan.FromSeconds(7.5), policy.GetDelay(4, jitterSample: 0));
        Assert.Equal(TimeSpan.FromSeconds(10), policy.GetDelay(4, jitterSample: 1));
        Assert.Equal(TimeSpan.FromSeconds(10), policy.GetDelay(100, jitterSample: 0.5));
    }

    [Theory]
    [InlineData(408)]
    [InlineData(425)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(599)]
    public void Evaluate_RetriesTransientHttpStatuses(int statusCode)
    {
        var decision = Policy().Evaluate(attemptsCompleted: 1, httpStatusCode: statusCode);

        Assert.True(decision.ShouldRetry);
        Assert.Equal(TimeSpan.FromSeconds(2), decision.Delay);
        Assert.Contains(statusCode.ToString(), decision.Reason);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(400)]
    [InlineData(404)]
    [InlineData(499)]
    public void Evaluate_StopsForNonTransientHttpStatuses(int statusCode)
    {
        var decision = Policy().Evaluate(attemptsCompleted: 0, httpStatusCode: statusCode);

        Assert.False(decision.ShouldRetry);
        Assert.Equal(TimeSpan.Zero, decision.Delay);
        Assert.Contains("not transient", decision.Reason);
    }

    [Fact]
    public void Evaluate_RetriesTransportErrorsUntilAttemptLimit()
    {
        var policy = Policy(maximumAttempts: 3);

        var first = policy.Evaluate(attemptsCompleted: 0);
        var final = policy.Evaluate(attemptsCompleted: 3);

        Assert.True(first.ShouldRetry);
        Assert.Equal(TimeSpan.FromSeconds(1), first.Delay);
        Assert.Contains("transport or worker", first.Reason);
        Assert.False(final.ShouldRetry);
        Assert.Contains("limit", final.Reason);
    }

    [Fact]
    public void Evaluate_UsesInjectedRandomSampleForProductionJitter()
    {
        var policy = new ExponentialBackoffRetryPolicy(
            new RetryPolicyOptions
            {
                MaximumAttempts = 3,
                BaseDelay = TimeSpan.FromSeconds(10),
                MaximumDelay = TimeSpan.FromMinutes(1),
                JitterRatio = 0.2
            },
            jitterProvider: () => 1);

        var decision = policy.Evaluate(attemptsCompleted: 0);

        Assert.Equal(TimeSpan.FromSeconds(12), decision.Delay);
    }

    [Fact]
    public void Evaluate_CancellationAlwaysStopsBeforeOtherConditions()
    {
        var decision = Policy(maximumAttempts: 1).Evaluate(
            attemptsCompleted: 1,
            httpStatusCode: 503,
            wasCancelled: true);

        Assert.Equal(RetryDecision.Stop("The operation was cancelled."), decision);
    }

    [Fact]
    public void Constructor_RejectsInvalidOptions()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Policy(maximumAttempts: 0));
        Assert.Throws<ArgumentException>(() => new ExponentialBackoffRetryPolicy(new RetryPolicyOptions
        {
            BaseDelay = TimeSpan.Zero
        }));
        Assert.Throws<ArgumentException>(() => new ExponentialBackoffRetryPolicy(new RetryPolicyOptions
        {
            BaseDelay = TimeSpan.FromSeconds(2),
            MaximumDelay = TimeSpan.FromSeconds(1)
        }));
        Assert.Throws<ArgumentException>(() => Policy(jitterRatio: -0.01));
        Assert.Throws<ArgumentException>(() => Policy(jitterRatio: 1.01));
    }

    [Theory]
    [InlineData(-1, 0.5)]
    [InlineData(0, -0.01)]
    [InlineData(0, 1.01)]
    public void GetDelay_RejectsInvalidArguments(int attemptsCompleted, double jitterSample)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Policy().GetDelay(attemptsCompleted, jitterSample));
    }

    [Fact]
    public void Evaluate_RejectsNegativeAttemptCount()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Policy().Evaluate(-1));
    }

    private static ExponentialBackoffRetryPolicy Policy(
        int maximumAttempts = 5,
        double jitterRatio = 0) =>
        new(new RetryPolicyOptions
        {
            MaximumAttempts = maximumAttempts,
            BaseDelay = TimeSpan.FromSeconds(1),
            MaximumDelay = TimeSpan.FromSeconds(10),
            JitterRatio = jitterRatio
        });
}
