using RorexAutoResume.Core.Abstractions;

namespace RorexAutoResume.Infrastructure.Dispatching;

/// <summary>
/// Limits concurrent access to one shared ChatGPT account and applies a
/// circuit-breaker cooldown across every worker after a usage-limit response.
/// </summary>
public sealed class SharedUsageGate : IDisposable
{
    private readonly SemaphoreSlim _concurrency;
    private readonly object _state = new();
    private readonly IClock _clock;
    private readonly TimeSpan _minimumStartInterval;
    private readonly TimeSpan _defaultCooldown;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private DateTimeOffset _lastStartedAtUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _blockedUntilUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public SharedUsageGate(
        int maximumConcurrency = 1,
        TimeSpan? minimumStartInterval = null,
        TimeSpan? defaultCooldown = null,
        IClock? clock = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        if (maximumConcurrency < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumConcurrency));
        }

        _minimumStartInterval = minimumStartInterval ?? TimeSpan.FromSeconds(5);
        _defaultCooldown = defaultCooldown ?? TimeSpan.FromMinutes(3);
        if (_minimumStartInterval < TimeSpan.Zero || _defaultCooldown <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumStartInterval));
        }

        _concurrency = new SemaphoreSlim(maximumConcurrency, maximumConcurrency);
        _clock = clock ?? SystemClock.Instance;
        _delay = delay ?? Task.Delay;
    }

    public DateTimeOffset BlockedUntilUtc
    {
        get
        {
            lock (_state)
            {
                return _blockedUntilUtc;
            }
        }
    }

    public async ValueTask<IAsyncDisposable> AcquireAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                TimeSpan wait;
                lock (_state)
                {
                    var now = _clock.UtcNow;
                    var nextStart = Max(_blockedUntilUtc, _lastStartedAtUtc + _minimumStartInterval);
                    wait = nextStart - now;
                    if (wait <= TimeSpan.Zero)
                    {
                        _lastStartedAtUtc = now;
                        return new Lease(_concurrency);
                    }
                }

                await _delay(wait, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            _concurrency.Release();
            throw;
        }
    }

    public DateTimeOffset ReportThrottle(TimeSpan? suggestedCooldown = null)
    {
        var cooldown = suggestedCooldown is { } value && value > TimeSpan.Zero
            ? value
            : _defaultCooldown;
        lock (_state)
        {
            var candidate = _clock.UtcNow + cooldown;
            if (candidate > _blockedUntilUtc)
            {
                _blockedUntilUtc = candidate;
            }

            return _blockedUntilUtc;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _concurrency.Dispose();
    }

    private static DateTimeOffset Max(DateTimeOffset left, DateTimeOffset right) =>
        left >= right ? left : right;

    private sealed class Lease(SemaphoreSlim semaphore) : IAsyncDisposable
    {
        private SemaphoreSlim? _semaphore = semaphore;

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _semaphore, null)?.Release();
            return ValueTask.CompletedTask;
        }
    }
}
