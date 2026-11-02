using System.Collections.Concurrent;
using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Core.Retry;
using RorexAutoResume.Infrastructure.Artifacts;
using RorexAutoResume.Infrastructure.Dispatching;
using RorexAutoResume.Infrastructure.Persistence;

namespace RorexAutoResume.Tests;

public sealed class JobDispatcherThrottleTests
{
    [Fact]
    public async Task ThrottleFromOneWorker_PausesEveryWorkerBeforeAnotherStart()
    {
        using var temporary = new TemporaryDirectory();
        await using var repository =
            new SqliteTailorJobRepository(Path.Combine(temporary.Path, "jobs.db"));
        await repository.InitializeAsync();
        var jobs = new[]
        {
            InfrastructureTestData.Job("throttle-one"),
            InfrastructureTestData.Job("throttle-two")
        };
        foreach (var job in jobs)
        {
            job.Queue(DateTimeOffset.UtcNow);
            await repository.AddAsync(job);
        }

        var starts = new ConcurrentQueue<DateTimeOffset>();
        var twoStarts = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = new[]
        {
            new ThrottlingWorker(starts, twoStarts),
            new ThrottlingWorker(starts, twoStarts)
        };
        var gate = new SharedUsageGate(
            maximumConcurrency: 1,
            minimumStartInterval: TimeSpan.Zero,
            defaultCooldown: TimeSpan.FromMilliseconds(200));
        await using var dispatcher = new JobDispatcher(
            repository,
            new NeverReachedArtifactGenerator(),
            workers,
            new ExponentialBackoffRetryPolicy(new RetryPolicyOptions
            {
                MaximumAttempts = 1,
                BaseDelay = TimeSpan.FromMilliseconds(1),
                MaximumDelay = TimeSpan.FromMilliseconds(1),
                JitterRatio = 0
            }),
            pollInterval: TimeSpan.FromMilliseconds(20),
            workerTimeout: TimeSpan.FromSeconds(5),
            usageGate: gate);

        await dispatcher.StartAsync();
        foreach (var job in jobs)
        {
            await dispatcher.EnqueueAsync(job.Id);
        }

        await twoStarts.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispatcher.StopAsync();

        var observed = starts.ToArray();
        Assert.True(observed.Length >= 2);
        Assert.True(
            observed[1] - observed[0] >= TimeSpan.FromMilliseconds(175),
            $"Workers started only {observed[1] - observed[0]} apart.");
    }

    private sealed class ThrottlingWorker(
        ConcurrentQueue<DateTimeOffset> starts,
        TaskCompletionSource twoStarts) : ITailorWorker
    {
        public Task<TailorWorkerResult> ExecuteAsync(
            TailorWorkerRequest request,
            IProgress<WorkerProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            starts.Enqueue(DateTimeOffset.UtcNow);
            if (starts.Count >= 2)
            {
                twoStarts.TrySetResult();
            }

            throw new TailorWorkerThrottleException(
                "Shared account throttled.",
                TimeSpan.FromMilliseconds(200));
        }
    }

    private sealed class NeverReachedArtifactGenerator : IStoredResumeArtifactGenerator
    {
        public Task<GeneratedArtifact> GenerateAsync(
            ArtifactGenerationRequest request,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Artifact generation should not run.");

        public Task<StoredArtifactSet> GenerateAndStoreAsync(
            ArtifactGenerationRequest request,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Artifact generation should not run.");
    }
}
