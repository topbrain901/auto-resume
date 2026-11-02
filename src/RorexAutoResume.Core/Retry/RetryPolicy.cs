namespace RorexAutoResume.Core.Retry;

public sealed record RetryPolicyOptions
{
    public int MaximumAttempts { get; init; } = 5;
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan MaximumDelay { get; init; } = TimeSpan.FromMinutes(5);
    public double JitterRatio { get; init; } = 0.2;
}

public sealed record RetryDecision(bool ShouldRetry, TimeSpan Delay, string Reason)
{
    public static RetryDecision Stop(string reason) => new(false, TimeSpan.Zero, reason);
}

public interface IRetryPolicy
{
    RetryDecision Evaluate(int attemptsCompleted, int? httpStatusCode = null, bool wasCancelled = false);
}

public sealed class ExponentialBackoffRetryPolicy : IRetryPolicy
{
    private readonly RetryPolicyOptions _options;
    private readonly Func<double> _jitterProvider;

    public ExponentialBackoffRetryPolicy(
        RetryPolicyOptions options,
        Func<double>? jitterProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.MaximumAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options.MaximumAttempts));
        }

        if (options.BaseDelay <= TimeSpan.Zero ||
            options.MaximumDelay < options.BaseDelay ||
            options.JitterRatio is < 0 or > 1)
        {
            throw new ArgumentException("Retry policy delays or jitter are invalid.", nameof(options));
        }

        _options = options;
        _jitterProvider = jitterProvider ?? Random.Shared.NextDouble;
    }

    public RetryDecision Evaluate(int attemptsCompleted, int? httpStatusCode = null, bool wasCancelled = false)
    {
        if (attemptsCompleted < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(attemptsCompleted));
        }

        if (wasCancelled)
        {
            return RetryDecision.Stop("The operation was cancelled.");
        }

        if (attemptsCompleted >= _options.MaximumAttempts)
        {
            return RetryDecision.Stop("The retry attempt limit was reached.");
        }

        if (httpStatusCode is { } status && !IsTransientHttpStatus(status))
        {
            return RetryDecision.Stop($"HTTP {status} is not transient.");
        }

        var reason = httpStatusCode is { } retryStatus
            ? $"HTTP {retryStatus} is transient."
            : "The operation failed with a transient transport or worker error.";

        return new RetryDecision(true, GetDelay(attemptsCompleted, _jitterProvider()), reason);
    }

    public TimeSpan GetDelay(int attemptsCompleted, double jitterSample = 0.5)
    {
        if (attemptsCompleted < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(attemptsCompleted));
        }

        if (jitterSample is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(jitterSample));
        }

        var exponent = Math.Min(30, attemptsCompleted);
        var exponentialMilliseconds = _options.BaseDelay.TotalMilliseconds * Math.Pow(2, exponent);
        var cappedMilliseconds = Math.Min(_options.MaximumDelay.TotalMilliseconds, exponentialMilliseconds);
        var jitterMultiplier = 1 + ((jitterSample * 2) - 1) * _options.JitterRatio;
        var jitteredMilliseconds = Math.Clamp(
            cappedMilliseconds * jitterMultiplier,
            1,
            _options.MaximumDelay.TotalMilliseconds);

        return TimeSpan.FromMilliseconds(jitteredMilliseconds);
    }

    public static bool IsTransientHttpStatus(int statusCode) =>
        statusCode is 408 or 425 or 429 || statusCode >= 500;
}
