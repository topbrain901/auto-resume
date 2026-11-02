using System.Security.Cryptography;
using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Core.Retry;
using RorexAutoResume.Infrastructure.Artifacts;
using RorexAutoResume.Infrastructure.Dispatching;
using RorexAutoResume.Infrastructure.Persistence;

namespace RorexAutoResume.Tests;

public sealed class JobDispatcherActivityTimeoutTests
{
    [Fact]
    public async Task QueuedJob_WaitsLongerThanWorkerTimeout_ThenCompletes()
    {
        using var temporary = new TemporaryDirectory();
        await using var repository =
            new SqliteTailorJobRepository(Path.Combine(temporary.Path, "jobs.db"));
        await repository.InitializeAsync();
        var first = InfrastructureTestData.Job("slow-first");
        var waiting = InfrastructureTestData.Job("waiting-second");
        first.Queue(DateTimeOffset.UtcNow);
        waiting.Queue(DateTimeOffset.UtcNow);
        await repository.AddAsync(first);
        await repository.AddAsync(waiting);

        await using var dispatcher = new JobDispatcher(
            repository,
            new TestArtifactGenerator(temporary.Path),
            [new SlowFirstWorker(first.Id)],
            new ExponentialBackoffRetryPolicy(new RetryPolicyOptions
            {
                MaximumAttempts = 1,
                BaseDelay = TimeSpan.FromMilliseconds(1),
                MaximumDelay = TimeSpan.FromMilliseconds(1),
                JitterRatio = 0
            }),
            pollInterval: TimeSpan.FromMilliseconds(10),
            workerTimeout: TimeSpan.FromMilliseconds(75),
            usageGate: new SharedUsageGate(minimumStartInterval: TimeSpan.Zero));

        await dispatcher.StartAsync();
        await dispatcher.EnqueueAsync(first.Id);
        await dispatcher.EnqueueAsync(waiting.Id);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        TailorJob? completed;
        do
        {
            await Task.Delay(20, timeout.Token);
            completed = await repository.GetAsync(waiting.Id, timeout.Token);
        }
        while (completed is not null && !completed.IsTerminal);

        await dispatcher.StopAsync();
        Assert.NotNull(completed);
        Assert.Equal(TailorJobStatus.Completed, completed!.Status);
        Assert.Equal(1, completed.Attempt);
    }

    [Fact]
    public async Task WorkerProgress_ExtendsTimeoutWhileResponseIsActive()
    {
        using var temporary = new TemporaryDirectory();
        await using var repository =
            new SqliteTailorJobRepository(Path.Combine(temporary.Path, "jobs.db"));
        await repository.InitializeAsync();
        var job = InfrastructureTestData.Job("activity-timeout");
        job.Queue(DateTimeOffset.UtcNow);
        await repository.AddAsync(job);

        await using var dispatcher = new JobDispatcher(
            repository,
            new TestArtifactGenerator(temporary.Path),
            [new HeartbeatWorker()],
            new ExponentialBackoffRetryPolicy(new RetryPolicyOptions
            {
                MaximumAttempts = 1,
                BaseDelay = TimeSpan.FromMilliseconds(1),
                MaximumDelay = TimeSpan.FromMilliseconds(1),
                JitterRatio = 0
            }),
            pollInterval: TimeSpan.FromMilliseconds(10),
            workerTimeout: TimeSpan.FromMilliseconds(75),
            usageGate: new SharedUsageGate(minimumStartInterval: TimeSpan.Zero));

        await dispatcher.StartAsync();
        await dispatcher.EnqueueAsync(job.Id);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        TailorJob? completed;
        do
        {
            await Task.Delay(20, timeout.Token);
            completed = await repository.GetAsync(job.Id, timeout.Token);
        }
        while (completed is not null && !completed.IsTerminal);

        await dispatcher.StopAsync();
        Assert.NotNull(completed);
        Assert.Equal(TailorJobStatus.Completed, completed!.Status);
    }

    private sealed class HeartbeatWorker : ITailorWorker
    {
        public async Task<TailorWorkerResult> ExecuteAsync(
            TailorWorkerRequest request,
            IProgress<WorkerProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            for (var index = 0; index < 6; index++)
            {
                await Task.Delay(40, cancellationToken);
                progress?.Report(new WorkerProgress(
                    35 + index,
                    "chatgpt_streaming",
                    "Observer heartbeat."));
            }

            return new TailorWorkerResult(InfrastructureTestData.Resume());
        }
    }

    private sealed class SlowFirstWorker(Guid slowJobId) : ITailorWorker
    {
        public async Task<TailorWorkerResult> ExecuteAsync(
            TailorWorkerRequest request,
            IProgress<WorkerProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (request.JobId == slowJobId)
            {
                for (var index = 0; index < 5; index++)
                {
                    await Task.Delay(40, cancellationToken);
                    progress?.Report(new WorkerProgress(
                        35 + index,
                        "chatgpt_streaming",
                        "Keeping the first worker active."));
                }
            }

            return new TailorWorkerResult(InfrastructureTestData.Resume());
        }
    }

    private sealed class TestArtifactGenerator(string root) : IStoredResumeArtifactGenerator
    {
        public Task<GeneratedArtifact> GenerateAsync(
            ArtifactGenerationRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedArtifact(
                "resume.pdf",
                "application/pdf",
                InfrastructureTestData.PdfBytes));

        public async Task<StoredArtifactSet> GenerateAndStoreAsync(
            ArtifactGenerationRequest request,
            CancellationToken cancellationToken = default)
        {
            var directory = Path.Combine(root, request.JobId.ToString("N"));
            Directory.CreateDirectory(directory);
            var pdfPath = Path.Combine(directory, "resume.pdf");
            await File.WriteAllBytesAsync(
                pdfPath,
                InfrastructureTestData.PdfBytes,
                cancellationToken);
            var bytes = await File.ReadAllBytesAsync(pdfPath, cancellationToken);
            var pdf = new TailorArtifact(
                "resume.pdf",
                pdfPath,
                "application/pdf",
                bytes.LongLength,
                Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                DateTimeOffset.UtcNow);
            return new StoredArtifactSet(
                directory,
                Path.Combine(directory, "resume.docx"),
                pdf);
        }
    }
}
