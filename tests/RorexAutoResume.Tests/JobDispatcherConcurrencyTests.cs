using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Core.Retry;
using RorexAutoResume.Infrastructure.Artifacts;
using RorexAutoResume.Infrastructure.Dispatching;
using RorexAutoResume.Infrastructure.Persistence;

namespace RorexAutoResume.Tests;

public sealed class JobDispatcherConcurrencyTests
{
    [Fact]
    public async Task FiveConfiguredWorkers_GenerateFiveResumesConcurrently()
    {
        using var temporary = new TemporaryDirectory();
        await using var repository =
            new SqliteTailorJobRepository(Path.Combine(temporary.Path, "jobs.db"));
        const int workerCount = 5;
        var jobs = Enumerable.Range(1, workerCount)
            .Select(index => InfrastructureTestData.Job($"parallel-{index}"))
            .ToArray();
        foreach (var job in jobs)
        {
            job.Queue(DateTimeOffset.UtcNow);
            await repository.AddAsync(job);
        }

        var state = new ConcurrencyState(workerCount);
        var workers = Enumerable.Range(0, workerCount)
            .Select(_ => (ITailorWorker)new BlockingWorker(state))
            .ToArray();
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
            workerTimeout: TimeSpan.FromSeconds(5));

        await dispatcher.StartAsync();
        foreach (var job in jobs)
        {
            await dispatcher.EnqueueAsync(job.Id);
        }

        await state.AllEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(workerCount, state.Maximum);
        state.Release.TrySetResult();
        await dispatcher.StopAsync();
    }

    [Fact]
    public async Task StableInvalidResponse_FailsWithoutAutomaticRegeneration()
    {
        using var temporary = new TemporaryDirectory();
        await using var repository =
            new SqliteTailorJobRepository(Path.Combine(temporary.Path, "jobs.db"));
        var job = InfrastructureTestData.Job("invalid-response");
        job.Queue(DateTimeOffset.UtcNow);
        await repository.AddAsync(job);
        var worker = new InvalidResponseWorker();
        await using var dispatcher = new JobDispatcher(
            repository,
            new NeverReachedArtifactGenerator(),
            [worker],
            new ExponentialBackoffRetryPolicy(new RetryPolicyOptions
            {
                MaximumAttempts = 5,
                BaseDelay = TimeSpan.FromMilliseconds(1),
                MaximumDelay = TimeSpan.FromMilliseconds(2),
                JitterRatio = 0
            }),
            pollInterval: TimeSpan.FromMilliseconds(10),
            workerTimeout: TimeSpan.FromSeconds(2));

        await dispatcher.StartAsync();
        await dispatcher.EnqueueAsync(job.Id);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        TailorJob? result;
        do
        {
            await Task.Delay(10, timeout.Token);
            result = await repository.GetAsync(job.Id, timeout.Token);
        }
        while (result is not null && !result.IsTerminal);

        await dispatcher.StopAsync();
        Assert.NotNull(result);
        Assert.Equal(TailorJobStatus.Failed, result!.Status);
        Assert.Equal(1, result.Attempt);
        Assert.Equal(1, worker.Executions);
    }

    [Fact]
    public async Task BracketedCompany_RequestsTheResumeAgain()
    {
        using var temporary = new TemporaryDirectory();
        await using var repository =
            new SqliteTailorJobRepository(Path.Combine(temporary.Path, "jobs.db"));
        var job = InfrastructureTestData.Job("bracketed-company");
        job.Queue(DateTimeOffset.UtcNow);
        await repository.AddAsync(job);
        var worker = new BracketedCompanyWorker();
        await using var dispatcher = new JobDispatcher(
            repository,
            new NeverReachedArtifactGenerator(),
            [worker],
            new ExponentialBackoffRetryPolicy(new RetryPolicyOptions
            {
                MaximumAttempts = 2,
                BaseDelay = TimeSpan.FromMilliseconds(1),
                MaximumDelay = TimeSpan.FromMilliseconds(1),
                JitterRatio = 0
            }),
            pollInterval: TimeSpan.FromMilliseconds(10),
            workerTimeout: TimeSpan.FromSeconds(2));

        await dispatcher.StartAsync();
        await dispatcher.EnqueueAsync(job.Id);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        TailorJob? result;
        do
        {
            await Task.Delay(10, timeout.Token);
            result = await repository.GetAsync(job.Id, timeout.Token);
        }
        while (result is not null && !result.IsTerminal);

        await dispatcher.StopAsync();
        Assert.NotNull(result);
        Assert.Equal(TailorJobStatus.Failed, result!.Status);
        Assert.Equal(2, result.Attempt);
        Assert.Equal(2, worker.Executions);
        Assert.Contains("brackets", result.LastError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ArtifactRetry_ReusesPersistedResumeWithoutCallingChatGptAgain()
    {
        using var temporary = new TemporaryDirectory();
        await using var repository =
            new SqliteTailorJobRepository(Path.Combine(temporary.Path, "jobs.db"));
        var job = InfrastructureTestData.Job("artifact-retry");
        job.Queue(DateTimeOffset.UtcNow);
        await repository.AddAsync(job);
        var worker = new CountingSuccessWorker();
        await using var dispatcher = new JobDispatcher(
            repository,
            new FailingArtifactGenerator(),
            [worker],
            new ExponentialBackoffRetryPolicy(new RetryPolicyOptions
            {
                MaximumAttempts = 2,
                BaseDelay = TimeSpan.FromMilliseconds(1),
                MaximumDelay = TimeSpan.FromMilliseconds(1),
                JitterRatio = 0
            }),
            pollInterval: TimeSpan.FromMilliseconds(10),
            workerTimeout: TimeSpan.FromSeconds(2));

        await dispatcher.StartAsync();
        await dispatcher.EnqueueAsync(job.Id);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        TailorJob? result;
        do
        {
            await Task.Delay(10, timeout.Token);
            result = await repository.GetAsync(job.Id, timeout.Token);
        }
        while (result is not null && !result.IsTerminal);

        await dispatcher.StopAsync();
        Assert.Equal(TailorJobStatus.Failed, result!.Status);
        Assert.Equal(2, result.Attempt);
        Assert.NotNull(result.Resume);
        Assert.Equal(1, worker.Executions);
    }

    [Fact]
    public async Task ArtifactOnlyRetry_BypassesSharedChatGptCooldown()
    {
        using var temporary = new TemporaryDirectory();
        await using var repository =
            new SqliteTailorJobRepository(Path.Combine(temporary.Path, "jobs.db"));
        var job = InfrastructureTestData.Job("artifact-cooldown-bypass");
        job.Queue(DateTimeOffset.UtcNow);
        job.Start(DateTimeOffset.UtcNow);
        job.RecordGeneratedResume(InfrastructureTestData.Resume(), DateTimeOffset.UtcNow);
        job.ScheduleRetry("Word was busy.", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        await repository.AddAsync(job);

        var worker = new CountingSuccessWorker();
        var gate = new SharedUsageGate(
            maximumConcurrency: 1,
            minimumStartInterval: TimeSpan.Zero,
            delay: (_, cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        gate.ReportThrottle(TimeSpan.FromHours(1));
        await using var dispatcher = new JobDispatcher(
            repository,
            new SuccessfulArtifactGenerator(temporary.Path),
            [worker],
            new ExponentialBackoffRetryPolicy(new RetryPolicyOptions
            {
                MaximumAttempts = 3,
                BaseDelay = TimeSpan.FromMilliseconds(1),
                MaximumDelay = TimeSpan.FromMilliseconds(1),
                JitterRatio = 0
            }),
            pollInterval: TimeSpan.FromMilliseconds(10),
            workerTimeout: TimeSpan.FromSeconds(2),
            usageGate: gate);

        await dispatcher.StartAsync();
        await dispatcher.EnqueueAsync(job.Id);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        TailorJob? result;
        do
        {
            await Task.Delay(10, timeout.Token);
            result = await repository.GetAsync(job.Id, timeout.Token);
        }
        while (result is not null && !result.IsTerminal);

        await dispatcher.StopAsync();
        Assert.Equal(TailorJobStatus.Completed, result!.Status);
        Assert.Equal(0, worker.Executions);
    }

    [Fact]
    public async Task WorkerRequest_CarriesDurableJobAndSubmissionRequestIds()
    {
        using var temporary = new TemporaryDirectory();
        await using var repository =
            new SqliteTailorJobRepository(Path.Combine(temporary.Path, "jobs.db"));
        var jobId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var input = InfrastructureTestData.Job("worker-request-ids").Input;
        var job = TailorJob.Create(
            input,
            "worker-request-ids",
            DateTimeOffset.UtcNow,
            maxAttempts: 1,
            id: jobId,
            requestId: requestId);
        job.Queue(DateTimeOffset.UtcNow);
        await repository.AddAsync(job);

        var worker = new CapturingWorker();
        await using var dispatcher = new JobDispatcher(
            repository,
            new SuccessfulArtifactGenerator(temporary.Path),
            [worker],
            new ExponentialBackoffRetryPolicy(new RetryPolicyOptions
            {
                MaximumAttempts = 1,
                BaseDelay = TimeSpan.FromMilliseconds(1),
                MaximumDelay = TimeSpan.FromMilliseconds(1),
                JitterRatio = 0
            }),
            pollInterval: TimeSpan.FromMilliseconds(10),
            workerTimeout: TimeSpan.FromSeconds(2));

        await dispatcher.StartAsync();
        await dispatcher.EnqueueAsync(job.Id);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (worker.Request is null)
        {
            await Task.Delay(10, timeout.Token);
        }

        await dispatcher.StopAsync();
        Assert.Equal(jobId, worker.Request.JobId);
        Assert.Equal(requestId, worker.Request.RequestId);
    }

    private sealed class ConcurrencyState(int expectedWorkers)
    {
        private int _active;
        private int _maximum;

        internal TaskCompletionSource AllEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Maximum => Volatile.Read(ref _maximum);

        internal void Enter()
        {
            var active = Interlocked.Increment(ref _active);
            while (true)
            {
                var maximum = Volatile.Read(ref _maximum);
                if (active <= maximum ||
                    Interlocked.CompareExchange(ref _maximum, active, maximum) == maximum)
                {
                    break;
                }
            }

            if (active >= expectedWorkers)
            {
                AllEntered.TrySetResult();
            }
        }

        internal void Exit() => Interlocked.Decrement(ref _active);
    }

    private sealed class BlockingWorker(ConcurrencyState state) : ITailorWorker
    {
        public async Task<TailorWorkerResult> ExecuteAsync(
            TailorWorkerRequest request,
            IProgress<WorkerProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            state.Enter();
            try
            {
                await state.Release.Task.WaitAsync(cancellationToken);
                return new TailorWorkerResult(InfrastructureTestData.Resume());
            }
            finally
            {
                state.Exit();
            }
        }
    }

    private sealed class InvalidResponseWorker : ITailorWorker
    {
        internal int Executions { get; private set; }

        public Task<TailorWorkerResult> ExecuteAsync(
            TailorWorkerRequest request,
            IProgress<WorkerProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Executions++;
            throw new TailorWorkerInvalidResponseException(
                "The stable response did not contain a valid resume.");
        }
    }

    private sealed class BracketedCompanyWorker : ITailorWorker
    {
        internal int Executions { get; private set; }

        public Task<TailorWorkerResult> ExecuteAsync(
            TailorWorkerRequest request,
            IProgress<WorkerProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Executions++;
            throw new TailorWorkerBracketedCompanyException(
                "ChatGPT enclosed a company name in brackets. The resume will be requested again.");
        }
    }

    private sealed class CountingSuccessWorker : ITailorWorker
    {
        internal int Executions { get; private set; }

        public Task<TailorWorkerResult> ExecuteAsync(
            TailorWorkerRequest request,
            IProgress<WorkerProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Executions++;
            return Task.FromResult(new TailorWorkerResult(InfrastructureTestData.Resume()));
        }
    }

    private sealed class CapturingWorker : ITailorWorker
    {
        internal TailorWorkerRequest? Request { get; private set; }

        public Task<TailorWorkerResult> ExecuteAsync(
            TailorWorkerRequest request,
            IProgress<WorkerProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new TailorWorkerResult(InfrastructureTestData.Resume()));
        }
    }

    private sealed class SuccessfulArtifactGenerator(string root) : IStoredResumeArtifactGenerator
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
            return new StoredArtifactSet(
                directory,
                Path.Combine(directory, "resume.docx"),
                InfrastructureTestData.Artifact(pdfPath));
        }
    }

    private sealed class NeverReachedArtifactGenerator : IStoredResumeArtifactGenerator
    {
        public Task<GeneratedArtifact> GenerateAsync(
            ArtifactGenerationRequest request,
            CancellationToken cancellationToken = default) =>
            throw new OperationCanceledException(cancellationToken);

        public Task<StoredArtifactSet> GenerateAndStoreAsync(
            ArtifactGenerationRequest request,
            CancellationToken cancellationToken = default) =>
            throw new OperationCanceledException(cancellationToken);
    }

    private sealed class FailingArtifactGenerator : IStoredResumeArtifactGenerator
    {
        public Task<GeneratedArtifact> GenerateAsync(
            ArtifactGenerationRequest request,
            CancellationToken cancellationToken = default) =>
            throw new IOException("Simulated local document failure.");

        public Task<StoredArtifactSet> GenerateAndStoreAsync(
            ArtifactGenerationRequest request,
            CancellationToken cancellationToken = default) =>
            throw new IOException("Simulated local document failure.");
    }
}
