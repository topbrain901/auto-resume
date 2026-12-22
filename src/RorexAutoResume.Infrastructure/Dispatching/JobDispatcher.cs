using System.Collections.Concurrent;
using System.Threading.Channels;
using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Core.Retry;
using RorexAutoResume.Infrastructure.Artifacts;
using RorexAutoResume.Infrastructure.Persistence;

namespace RorexAutoResume.Infrastructure.Dispatching;

public interface IJobDispatcher
{
    bool IsRunning { get; }

    /// <summary>
    /// How many resumes can be generated at the same time. Callers use this
    /// to keep that many jobs queued while they do other work.
    /// </summary>
    int WorkerCount { get; }
    Task StartAsync(CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
    ValueTask EnqueueAsync(Guid jobId, CancellationToken cancellationToken = default);
    ValueTask RestartAsync(
        Guid jobId,
        long submissionRevision,
        CancellationToken cancellationToken = default);
    Task<TailorJob?> CancelAsync(Guid jobId, string? reason = null, CancellationToken cancellationToken = default);
    Task<TailorJob?> RetryAsync(Guid jobId, CancellationToken cancellationToken = default);
}

public sealed class JobDispatcher : IJobDispatcher, IAsyncDisposable
{
    private readonly ITailorJobRepository _repository;
    private readonly IStoredResumeArtifactGenerator _artifacts;
    private readonly IReadOnlyList<ITailorWorker> _workers;
    private readonly IRetryPolicy _retryPolicy;
    private readonly IClock _clock;
    private readonly SharedUsageGate _usageGate;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _workerTimeout;
    private readonly Channel<JobWorkItem> _queue;
    private readonly IReadOnlyList<Channel<JobWorkItem>> _workerQueues;
    private readonly ConcurrentDictionary<JobWorkItem, byte> _scheduled = new();
    private readonly ConcurrentDictionary<Guid, int> _workerAssignments = new();
    private readonly ConcurrentDictionary<Guid, RunningExecution> _running = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private CancellationTokenSource? _lifetime;
    private Task[] _backgroundTasks = [];

    public JobDispatcher(
        ITailorJobRepository repository,
        IStoredResumeArtifactGenerator artifacts,
        IEnumerable<ITailorWorker> workers,
        IRetryPolicy retryPolicy,
        TimeSpan? pollInterval = null,
        TimeSpan? workerTimeout = null,
        IClock? clock = null,
        int queueCapacity = 1_000,
        SharedUsageGate? usageGate = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _artifacts = artifacts ?? throw new ArgumentNullException(nameof(artifacts));
        _workers = workers?.ToArray() ?? throw new ArgumentNullException(nameof(workers));
        if (_workers.Count is < 1 or > 10)
        {
            throw new ArgumentOutOfRangeException(nameof(workers), "The worker pool must contain between 1 and 10 workers.");
        }

        _retryPolicy = retryPolicy ?? throw new ArgumentNullException(nameof(retryPolicy));
        _clock = clock ?? SystemClock.Instance;
        _usageGate = usageGate ?? new SharedUsageGate(
            maximumConcurrency: _workers.Count,
            minimumStartInterval: TimeSpan.Zero,
            clock: _clock);
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(2);
        _workerTimeout = workerTimeout ?? TimeSpan.FromMinutes(5);
        if (_pollInterval <= TimeSpan.Zero || _workerTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(pollInterval));
        }

        if (queueCapacity < _workers.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(queueCapacity));
        }

        _queue = Channel.CreateBounded<JobWorkItem>(new BoundedChannelOptions(queueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
        _workerQueues = Enumerable.Range(0, _workers.Count)
            .Select(_ => Channel.CreateUnbounded<JobWorkItem>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            }))
            .ToArray();
    }

    public bool IsRunning => _lifetime is { IsCancellationRequested: false };

    public int WorkerCount => _workers.Count;

    public event EventHandler<Guid>? JobChanged;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsRunning)
            {
                return;
            }

            if (_lifetime is not null)
            {
                throw new InvalidOperationException("A stopped dispatcher cannot be restarted.");
            }

            await RecoverAsync(cancellationToken).ConfigureAwait(false);
            _lifetime = new CancellationTokenSource();
            var tasks = new List<Task>(_workers.Count + 1)
            {
                Task.Run(() => SchedulerLoopAsync(_lifetime.Token), CancellationToken.None)
            };
            tasks.AddRange(_workers.Select((worker, index) =>
                Task.Run(() => WorkerLoopAsync(worker, index, _lifetime.Token), CancellationToken.None)));
            _backgroundTasks = tasks.ToArray();
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_lifetime is null)
            {
                return;
            }

            _lifetime.Cancel();
            foreach (var cancellation in _running.Values)
            {
                TryCancel(cancellation);
            }

            await Task.WhenAll(_backgroundTasks).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async ValueTask EnqueueAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        if (jobId == Guid.Empty)
        {
            throw new ArgumentException("A job id is required.", nameof(jobId));
        }

        var job = await _repository.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job is null)
        {
            return;
        }

        await EnqueueWorkAsync(
                new JobWorkItem(jobId, job.SubmissionRevision),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask RestartAsync(
        Guid jobId,
        long submissionRevision,
        CancellationToken cancellationToken = default)
    {
        if (jobId == Guid.Empty || submissionRevision < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(submissionRevision));
        }

        if (_running.TryGetValue(jobId, out var running) &&
            running.Revision < submissionRevision)
        {
            TryCancel(running);
        }

        foreach (var stale in _scheduled.Keys.Where(
                     item => item.JobId == jobId && item.Revision < submissionRevision))
        {
            _scheduled.TryRemove(stale, out _);
        }

        await EnqueueWorkAsync(new JobWorkItem(jobId, submissionRevision), cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask EnqueueWorkAsync(
        JobWorkItem workItem,
        CancellationToken cancellationToken)
    {
        if (!_scheduled.TryAdd(workItem, 0))
        {
            return;
        }

        try
        {
            var writer = _workerAssignments.TryGetValue(workItem.JobId, out var workerIndex)
                ? _workerQueues[workerIndex].Writer
                : _queue.Writer;
            await writer.WriteAsync(workItem, cancellationToken).ConfigureAwait(false);
            RaiseChanged(workItem.JobId);
        }
        catch
        {
            _scheduled.TryRemove(workItem, out _);
            throw;
        }
    }

    public async Task<TailorJob?> CancelAsync(
        Guid jobId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var job = await MutateAsync(
            jobId,
            value => value.RequestCancellation(reason, _clock.UtcNow),
            cancellationToken).ConfigureAwait(false);
        if (job is null)
        {
            return null;
        }

        if (_running.TryGetValue(jobId, out var runningCancellation))
        {
            TryCancel(runningCancellation);
        }

        await EnqueueAsync(jobId, cancellationToken).ConfigureAwait(false);
        return job;
    }

    public async Task<TailorJob?> RetryAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        var job = await MutateAsync(
            jobId,
            value =>
            {
                value.RequestManualRetry(_clock.UtcNow);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
        if (job is not null)
        {
            await EnqueueAsync(jobId, cancellationToken).ConfigureAwait(false);
        }

        return job;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _lifetime?.Dispose();
        foreach (var cancellation in _running.Values)
        {
            cancellation.Cancellation.Dispose();
        }

        _usageGate.Dispose();
        _lifecycle.Dispose();
    }

    private async Task RecoverAsync(CancellationToken cancellationToken)
    {
        var jobs = await _repository.GetPendingAsync(
            DateTimeOffset.MaxValue,
            10_000,
            cancellationToken).ConfigureAwait(false);
        foreach (var job in jobs)
        {
            var expected = job.Version;
            if (job.RecoverAfterRestart(_clock.UtcNow))
            {
                try
                {
                    await _repository.SaveAsync(job, expected, cancellationToken).ConfigureAwait(false);
                    RaiseChanged(job.Id);
                }
                catch (TailorJobConcurrencyException)
                {
                    // Another process or UI mutation won the optimistic update.
                }
            }
        }
    }

    private async Task SchedulerLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var due = await _repository.GetPendingAsync(
                    _clock.UtcNow,
                    500,
                    cancellationToken).ConfigureAwait(false);
                foreach (var job in due)
                {
                    await EnqueueAsync(job.Id, cancellationToken).ConfigureAwait(false);
                }

                await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task WorkerLoopAsync(
        ITailorWorker worker,
        int workerIndex,
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var workItem = await ReadNextWorkItemAsync(workerIndex, cancellationToken).ConfigureAwait(false);
                try
                {
                    await ProcessAsync(workItem, worker, workerIndex, cancellationToken).ConfigureAwait(false);
                }
                catch (TailorJobConcurrencyException)
                {
                    // A cancellation or another dispatcher instance won the state transition.
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    await HandleFailureAsync(
                            workItem.JobId,
                            workItem.Revision,
                            exception,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                finally
                {
                    _scheduled.TryRemove(workItem, out _);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task<JobWorkItem> ReadNextWorkItemAsync(
        int workerIndex,
        CancellationToken cancellationToken)
    {
        var assignedReader = _workerQueues[workerIndex].Reader;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (assignedReader.TryRead(out var assignedWorkItem))
            {
                return assignedWorkItem;
            }

            if (_queue.Reader.TryRead(out var availableWorkItem))
            {
                return availableWorkItem;
            }

            using var waitCancellation =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var assignedReady = assignedReader.WaitToReadAsync(waitCancellation.Token).AsTask();
            var availableReady = _queue.Reader.WaitToReadAsync(waitCancellation.Token).AsTask();
            var completed = await Task.WhenAny(assignedReady, availableReady).ConfigureAwait(false);
            await completed.ConfigureAwait(false);
            waitCancellation.Cancel();
        }
    }

    private async Task ProcessAsync(
        JobWorkItem workItem,
        ITailorWorker worker,
        int workerIndex,
        CancellationToken dispatcherCancellation)
    {
        var jobId = workItem.JobId;
        var job = await _repository.GetAsync(jobId, dispatcherCancellation).ConfigureAwait(false);
        if (job is null || job.IsTerminal || job.SubmissionRevision != workItem.Revision)
        {
            return;
        }

        if (job.Status == TailorJobStatus.CancellationRequested)
        {
            await ConfirmCancellationAsync(job, dispatcherCancellation).ConfigureAwait(false);
            return;
        }

        if (job.Status == TailorJobStatus.Accepted)
        {
            var expected = job.Version;
            job.Queue(_clock.UtcNow);
            await _repository.SaveAsync(job, expected, dispatcherCancellation).ConfigureAwait(false);
            RaiseChanged(job.Id);
        }

        if (job.Status is not (TailorJobStatus.Queued or TailorJobStatus.Retrying) ||
            job.NextAttemptAtUtc is { } due && due > _clock.UtcNow)
        {
            return;
        }

        IAsyncDisposable? usageLease = null;
        if (job.Resume is null)
        {
            usageLease = await _usageGate.AcquireAsync(dispatcherCancellation)
                .ConfigureAwait(false);
        }

        await using var usageLeaseScope = usageLease;
        job = await _repository.GetAsync(jobId, dispatcherCancellation).ConfigureAwait(false);
        if (job is null || job.IsTerminal || job.SubmissionRevision != workItem.Revision)
        {
            return;
        }

        if (job.Status == TailorJobStatus.CancellationRequested)
        {
            await ConfirmCancellationAsync(job, dispatcherCancellation).ConfigureAwait(false);
            return;
        }

        if (job.Status is not (TailorJobStatus.Queued or TailorJobStatus.Retrying) ||
            job.NextAttemptAtUtc is { } refreshedDue && refreshedDue > _clock.UtcNow)
        {
            return;
        }

        _workerAssignments.TryAdd(jobId, workerIndex);
        var startVersion = job.Version;
        job.Start(_clock.UtcNow);
        await _repository.SaveAsync(job, startVersion, dispatcherCancellation).ConfigureAwait(false);
        RaiseChanged(job.Id);

        using var timeout = new CancellationTokenSource(_workerTimeout);
        using var jobCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            dispatcherCancellation,
            timeout.Token);
        var runningExecution = new RunningExecution(workItem.Revision, jobCancellation);
        if (!_running.TryAdd(job.Id, runningExecution))
        {
            return;
        }

        var progressChannel = Channel.CreateUnbounded<WorkerProgress>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        var progressPump = PersistProgressAsync(
            job.Id,
            workItem.Revision,
            progressChannel.Reader,
            dispatcherCancellation);
        var progress = new InlineProgress<WorkerProgress>(value =>
        {
            // Worker progress is an activity heartbeat. Reset the timeout while
            // ChatGPT is visibly streaming instead of enforcing a fixed wall clock.
            timeout.CancelAfter(_workerTimeout);
            progressChannel.Writer.TryWrite(value);
        });

        try
        {
            TailorWorkerResult result;
            if (job.Resume is not null)
            {
                result = new TailorWorkerResult(job.Resume);
                progress.Report(new WorkerProgress(
                    95,
                    "artifact_generation",
                    "Using the already validated resume JSON; ChatGPT will not be called again."));
            }
            else
            {
                if (usageLeaseScope is null)
                {
                    throw new InvalidOperationException(
                        "ChatGPT execution started without acquiring the shared-account gate.");
                }

                result = await worker.ExecuteAsync(
                    new TailorWorkerRequest(
                        job.Id,
                        job.CurrentRequestId,
                        job.Input,
                        job.Attempt,
                        job.RetryCycle),
                    progress,
                    jobCancellation.Token).ConfigureAwait(false);

                // Release the account as soon as ChatGPT is finished. Local
                // artifact generation does not consume shared account capacity.
                await usageLeaseScope.DisposeAsync().ConfigureAwait(false);
            }

            progressChannel.Writer.TryComplete();
            await progressPump.ConfigureAwait(false);

            var current = await _repository.GetAsync(job.Id, dispatcherCancellation).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The running job disappeared.");
            if (current.SubmissionRevision != workItem.Revision)
            {
                return;
            }

            if (current.IsCancellationRequested)
            {
                await ConfirmCancellationAsync(current, dispatcherCancellation).ConfigureAwait(false);
                return;
            }

            if (current.Resume is null)
            {
                var generatedVersion = current.Version;
                current.RecordGeneratedResume(result.Resume, _clock.UtcNow);
                await _repository.SaveAsync(current, generatedVersion, dispatcherCancellation)
                    .ConfigureAwait(false);
                RaiseChanged(current.Id);
            }

            var stored = await _artifacts.GenerateAndStoreAsync(
                new ArtifactGenerationRequest(
                    job.Id,
                    current.Input.Company,
                    current.Input.Title,
                    current.Resume ?? result.Resume,
                    current.Input.LegalName),
                jobCancellation.Token).ConfigureAwait(false);
            current = await _repository.GetAsync(job.Id, dispatcherCancellation).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The running job disappeared.");
            if (current.SubmissionRevision != workItem.Revision)
            {
                return;
            }

            var expected = current.Version;
            if (current.IsCancellationRequested)
            {
                await ConfirmCancellationAsync(current, dispatcherCancellation).ConfigureAwait(false);
                return;
            }

            current.Complete(current.Resume ?? result.Resume, stored.Pdf, _clock.UtcNow);
            await _repository.SaveAsync(current, expected, dispatcherCancellation).ConfigureAwait(false);
            RaiseChanged(current.Id);
        }
        catch (Exception exception) when (exception is not TailorJobConcurrencyException)
        {
            progressChannel.Writer.TryComplete();
            try
            {
                await progressPump.ConfigureAwait(false);
            }
            catch (Exception) when (!dispatcherCancellation.IsCancellationRequested)
            {
                // The job outcome remains authoritative if progress persistence failed.
            }
            catch (OperationCanceledException)
            {
            }

            var retryNotBefore = exception is TailorWorkerThrottleException throttle
                ? _usageGate.ReportThrottle(throttle.SuggestedCooldown)
                : (DateTimeOffset?)null;
            await HandleFailureAsync(
                    job.Id,
                    workItem.Revision,
                    exception,
                    dispatcherCancellation,
                    retryNotBefore)
                .ConfigureAwait(false);
        }
        finally
        {
            if (_running.TryGetValue(job.Id, out var running) &&
                ReferenceEquals(running, runningExecution))
            {
                _running.TryRemove(job.Id, out _);
            }
        }
    }

    private async Task PersistProgressAsync(
        Guid jobId,
        long submissionRevision,
        ChannelReader<WorkerProgress> reader,
        CancellationToken cancellationToken)
    {
        await foreach (var progress in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            var current = await _repository.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
            if (current?.Status != TailorJobStatus.Running ||
                current.SubmissionRevision != submissionRevision)
            {
                return;
            }

            var expected = current.Version;
            current.ReportProgress(
                Math.Clamp(progress.Percent, 0, 100),
                string.IsNullOrWhiteSpace(progress.Stage) ? "running" : progress.Stage,
                progress.Message,
                _clock.UtcNow);
            try
            {
                await _repository.SaveAsync(current, expected, cancellationToken).ConfigureAwait(false);
                RaiseChanged(jobId);
            }
            catch (TailorJobConcurrencyException)
            {
                // Cancellation or another newer progress report won this update.
            }
        }
    }

    private async Task HandleFailureAsync(
        Guid jobId,
        long submissionRevision,
        Exception exception,
        CancellationToken dispatcherCancellation,
        DateTimeOffset? retryNotBeforeUtc = null)
    {
        using var persistenceTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cancellationToken = dispatcherCancellation.IsCancellationRequested
            ? persistenceTimeout.Token
            : dispatcherCancellation;
        var current = await _repository.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (current is null ||
            current.IsTerminal ||
            current.SubmissionRevision != submissionRevision)
        {
            return;
        }

        if (exception is OperationCanceledException &&
            current.Status == TailorJobStatus.Queued &&
            current.History.LastOrDefault()?.Type == TailorJobEventType.ManualRetryRequested)
        {
            // Retry was clicked while cancellation was still being confirmed.
            // Keep the fresh queued state; the scheduler will admit it after
            // this cancelled execution releases its scheduled-work slot.
            return;
        }

        var expected = current.Version;
        if (current.IsCancellationRequested)
        {
            current.ConfirmCancellation(_clock.UtcNow);
        }
        else
        {
            var timedOut = exception is OperationCanceledException && !dispatcherCancellation.IsCancellationRequested;
            var error = timedOut
                ? "The worker timed out."
                : SanitizeError(exception);
            var decision = exception switch
            {
                TailorWorkerLoginRequiredException =>
                    RetryDecision.Stop("ChatGPT sign-in is required."),
                TailorWorkerConfigurationException =>
                    RetryDecision.Stop("The resume worker is not configured correctly."),
                TailorWorkerInvalidResponseException =>
                    RetryDecision.Stop("ChatGPT returned a completed response that was not a valid resume."),
                _ => _retryPolicy.Evaluate(
                    current.Attempt,
                    httpStatusCode: exception is TailorWorkerThrottleException ? 429 : null,
                    wasCancelled: false)
            };
            if (decision.ShouldRetry && current.Status is TailorJobStatus.Running or TailorJobStatus.Queued)
            {
                var retryAt = _clock.UtcNow + decision.Delay;
                if (retryNotBeforeUtc is { } minimum && minimum > retryAt)
                {
                    retryAt = minimum;
                }

                current.ScheduleRetry(error, retryAt, _clock.UtcNow);
            }
            else
            {
                current.Fail(error, _clock.UtcNow);
            }
        }

        await _repository.SaveAsync(current, expected, cancellationToken).ConfigureAwait(false);
        RaiseChanged(jobId);
    }

    private async Task ConfirmCancellationAsync(TailorJob job, CancellationToken cancellationToken)
    {
        var expected = job.Version;
        job.ConfirmCancellation(_clock.UtcNow);
        await _repository.SaveAsync(job, expected, cancellationToken).ConfigureAwait(false);
        RaiseChanged(job.Id);
    }

    private async Task<TailorJob?> MutateAsync(
        Guid jobId,
        Func<TailorJob, bool> mutation,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var job = await _repository.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
            if (job is null)
            {
                return null;
            }

            var expected = job.Version;
            if (!mutation(job))
            {
                return job;
            }

            try
            {
                await _repository.SaveAsync(job, expected, cancellationToken).ConfigureAwait(false);
                RaiseChanged(jobId);
                return job;
            }
            catch (TailorJobConcurrencyException) when (attempt < 3)
            {
            }
        }

        throw new InvalidOperationException("The job changed too frequently to update.");
    }

    private void RaiseChanged(Guid jobId)
    {
        var handlers = JobChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (EventHandler<Guid> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, jobId);
            }
            catch
            {
                // UI notification failures must not interrupt durable processing.
            }
        }
    }

    private static string SanitizeError(Exception exception)
    {
        var text = exception.Message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (text.Length == 0)
        {
            text = exception.GetType().Name;
        }

        return text.Length <= 500 ? text : text[..500];
    }

    private static void TryCancel(RunningExecution execution)
    {
        try
        {
            execution.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The worker completed between the dictionary lookup and cancellation.
        }
    }

    private sealed class InlineProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }

    private sealed record RunningExecution(
        long Revision,
        CancellationTokenSource Cancellation);

    private readonly record struct JobWorkItem(Guid JobId, long Revision);
}
