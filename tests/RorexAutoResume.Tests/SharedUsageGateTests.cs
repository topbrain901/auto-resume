using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Infrastructure.Dispatching;

namespace RorexAutoResume.Tests;

public sealed class SharedUsageGateTests
{
    [Fact]
    public async Task AcquireAsync_SerializesWorkersAndHonorsSharedThrottleDeadline()
    {
        var clock = new AdjustableClock(InfrastructureTestData.Epoch);
        var observedDelays = new List<TimeSpan>();
        using var gate = new SharedUsageGate(
            maximumConcurrency: 1,
            minimumStartInterval: TimeSpan.Zero,
            defaultCooldown: TimeSpan.FromMinutes(3),
            clock: clock,
            delay: (delay, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                observedDelays.Add(delay);
                clock.Advance(delay);
                return Task.CompletedTask;
            });

        await using var first = await gate.AcquireAsync();
        var secondTask = gate.AcquireAsync().AsTask();
        Assert.False(secondTask.IsCompleted);

        var deadline = gate.ReportThrottle();
        Assert.Equal(InfrastructureTestData.Epoch.AddMinutes(3), deadline);
        await first.DisposeAsync();

        await using var second = await secondTask;
        Assert.Equal([TimeSpan.FromMinutes(3)], observedDelays);
        Assert.Equal(deadline, clock.UtcNow);
    }

    [Fact]
    public void ReportThrottle_NeverShortensAnExistingCooldown()
    {
        var clock = new AdjustableClock(InfrastructureTestData.Epoch);
        using var gate = new SharedUsageGate(clock: clock);

        var first = gate.ReportThrottle(TimeSpan.FromMinutes(5));
        clock.Advance(TimeSpan.FromMinutes(1));
        var second = gate.ReportThrottle(TimeSpan.FromMinutes(1));

        Assert.Equal(first, second);
    }

    private sealed class AdjustableClock(DateTimeOffset utcNow) : IClock
    {
        public DateTimeOffset UtcNow { get; private set; } = utcNow;

        public void Advance(TimeSpan duration) => UtcNow += duration;
    }
}
