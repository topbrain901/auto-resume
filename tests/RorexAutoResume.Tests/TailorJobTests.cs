using RorexAutoResume.Core.Domain;
using RorexAutoResume.Core.Models;

namespace RorexAutoResume.Tests;

public sealed class TailorJobTests
{
    private static readonly DateTimeOffset Epoch = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly Guid JobId = Guid.Parse("93fb647d-6fc9-4f34-9460-758046ba93b1");

    [Fact]
    public void Create_InitializesAcceptedJobAndFirstEvent()
    {
        var job = CreateJob(idempotencyKey: "  stable-key  ");

        Assert.Equal(JobId, job.Id);
        Assert.Equal("stable-key", job.IdempotencyKey);
        Assert.Equal(TailorJobStatus.Accepted, job.Status);
        Assert.Equal(Epoch, job.NextAttemptAtUtc);
        Assert.Equal(1, job.Version);
        var accepted = Assert.Single(job.History);
        Assert.Equal(1, accepted.Sequence);
        Assert.Equal(TailorJobEventType.Accepted, accepted.Type);
        Assert.Equal(TailorJobStatus.Accepted, accepted.Status);
    }

    [Fact]
    public void HappyPath_TracksProgressAndCompletesWithArtifact()
    {
        var job = CreateJob();
        var queuedAt = Epoch.AddSeconds(1);
        var startedAt = Epoch.AddSeconds(2);
        var completedAt = Epoch.AddSeconds(4);

        job.Queue(queuedAt, "Ready.");
        job.Start(startedAt);
        job.ReportProgress(45, "  tailoring  ", "  Rewriting experience.  ", Epoch.AddSeconds(3));
        job.Complete(Resume(), Artifact(completedAt), completedAt);

        Assert.Equal(TailorJobStatus.Completed, job.Status);
        Assert.True(job.IsTerminal);
        Assert.Equal(1, job.Attempt);
        Assert.Equal(100, job.Progress);
        Assert.Equal("completed", job.Stage);
        Assert.Equal(startedAt, job.StartedAtUtc);
        Assert.Equal(completedAt, job.FinishedAtUtc);
        Assert.NotNull(job.Resume);
        Assert.NotNull(job.Artifact);
        Assert.Null(job.NextAttemptAtUtc);
        Assert.Equal(
            [
                TailorJobEventType.Accepted,
                TailorJobEventType.Queued,
                TailorJobEventType.Started,
                TailorJobEventType.ProgressChanged,
                TailorJobEventType.Completed
            ],
            job.History.Select(entry => entry.Type));
        Assert.Equal(Enumerable.Range(1, 5).Select(value => (long)value), job.History.Select(entry => entry.Sequence));
        Assert.Equal("Rewriting experience.", job.History[3].Message);
    }

    [Fact]
    public void AutomaticRetry_EnforcesDueTimeAndFailsWhenAttemptBudgetIsExhausted()
    {
        var job = CreateJob(maxAttempts: 2);
        job.Queue(Epoch);
        job.Start(Epoch);
        var retryAt = Epoch.AddMinutes(1);
        job.ScheduleRetry("  temporary outage  ", retryAt, Epoch.AddSeconds(1));

        var exception = Assert.Throws<InvalidOperationException>(() => job.Start(retryAt.AddTicks(-1)));
        Assert.Contains(retryAt.ToString("O"), exception.Message);
        Assert.Equal(TailorJobStatus.Retrying, job.Status);
        Assert.Equal(1, job.Attempt);

        job.Start(retryAt);
        job.ScheduleRetry("permanent after budget", retryAt.AddMinutes(1), retryAt.AddSeconds(1));

        Assert.Equal(TailorJobStatus.Failed, job.Status);
        Assert.Equal(2, job.Attempt);
        Assert.Equal("permanent after budget", job.LastError);
        Assert.Null(job.NextAttemptAtUtc);
        Assert.Equal(TailorJobEventType.Failed, job.History[^1].Type);
    }

    [Fact]
    public void ManualRetry_ResetsAttemptStateAndStartsNewRetryCycle()
    {
        var job = CreateJob(maxAttempts: 1);
        job.Queue(Epoch);
        job.Start(Epoch);
        job.ReportProgress(80, "rendering", null, Epoch.AddSeconds(1));
        job.Fail("  worker failed  ", Epoch.AddSeconds(2));

        job.RequestManualRetry(Epoch.AddMinutes(1));

        Assert.Equal(TailorJobStatus.Queued, job.Status);
        Assert.Equal(0, job.Attempt);
        Assert.Equal(1, job.RetryCycle);
        Assert.Equal(0, job.Progress);
        Assert.Null(job.LastError);
        Assert.Null(job.FinishedAtUtc);
        Assert.Equal(Epoch.AddMinutes(1), job.NextAttemptAtUtc);
        Assert.Equal(TailorJobEventType.ManualRetryRequested, job.History[^1].Type);

        job.Start(Epoch.AddMinutes(1));
        Assert.Equal(1, job.Attempt);
        Assert.Equal(Epoch, job.StartedAtUtc);
    }

    [Fact]
    public void ManualRetry_AfterArtifactFailure_PreservesValidatedResume()
    {
        var job = CreateJob(maxAttempts: 1);
        var resume = Resume();
        job.Queue(Epoch);
        job.Start(Epoch);
        job.RecordGeneratedResume(resume, Epoch.AddSeconds(1));
        job.Fail("Microsoft Word was busy.", Epoch.AddSeconds(2));

        job.RequestManualRetry(Epoch.AddMinutes(1));

        Assert.Equal(TailorJobStatus.Queued, job.Status);
        Assert.Same(resume, job.Resume);
        Assert.Null(job.Artifact);
        Assert.Contains("artifact retry", job.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            "True",
            job.History[^1].Details!["reuseValidatedResume"]);
    }

    [Fact]
    public void ProvideResume_QueuesValidatedManualContentForArtifactGeneration()
    {
        var job = CreateJob();
        var resume = Resume();
        job.Queue(Epoch);

        job.ProvideResume(resume, Epoch.AddSeconds(1));

        Assert.Equal(TailorJobStatus.Queued, job.Status);
        Assert.Same(resume, job.Resume);
        Assert.Null(job.Artifact);
        Assert.Equal(TailorJobEventType.ResumeProvided, job.History[^1].Type);
        Assert.Contains("provided manually", job.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ManualRetry_RequeuesCancelledJobAndClearsCancellation()
    {
        var job = CreateJob();
        job.Queue(Epoch);
        job.Start(Epoch);
        job.ReportProgress(38, "tailoring", null, Epoch.AddSeconds(1));
        job.RequestCancellation("desktop_user", Epoch.AddSeconds(2));
        job.ConfirmCancellation(Epoch.AddSeconds(3));

        job.RequestManualRetry(Epoch.AddMinutes(1));

        Assert.Equal(TailorJobStatus.Queued, job.Status);
        Assert.Equal(0, job.Attempt);
        Assert.Equal(1, job.RetryCycle);
        Assert.Equal(0, job.Progress);
        Assert.Null(job.CancellationRequestedAtUtc);
        Assert.Null(job.CancellationReason);
        Assert.Null(job.FinishedAtUtc);
        Assert.Equal(Epoch.AddMinutes(1), job.NextAttemptAtUtc);
        Assert.Equal(TailorJobEventType.ManualRetryRequested, job.History[^1].Type);
    }

    [Fact]
    public void ManualRetry_RequeuesCancellationPendingJob()
    {
        var job = CreateJob();
        job.Queue(Epoch);
        job.Start(Epoch);
        job.RequestCancellation("desktop_user", Epoch.AddSeconds(1));

        job.RequestManualRetry(Epoch.AddSeconds(2));

        Assert.Equal(TailorJobStatus.Queued, job.Status);
        Assert.Null(job.CancellationRequestedAtUtc);
        Assert.Null(job.CancellationReason);
        Assert.Equal(Epoch.AddSeconds(2), job.NextAttemptAtUtc);
        Assert.Equal(TailorJobEventType.ManualRetryRequested, job.History[^1].Type);
    }

    [Fact]
    public void ManualRetry_RequeuesCompletedJobAndClearsPreviousResult()
    {
        var job = CreateJob();
        job.Queue(Epoch);
        job.Start(Epoch);
        job.Complete(Resume(), Artifact(Epoch.AddSeconds(1)), Epoch.AddSeconds(1));

        job.RequestManualRetry(Epoch.AddMinutes(1));

        Assert.Equal(TailorJobStatus.Queued, job.Status);
        Assert.Equal(0, job.Attempt);
        Assert.Equal(1, job.RetryCycle);
        Assert.Equal(0, job.Progress);
        Assert.Null(job.Resume);
        Assert.Null(job.Artifact);
        Assert.Null(job.FinishedAtUtc);
        Assert.Equal(Epoch.AddMinutes(1), job.NextAttemptAtUtc);
        Assert.Equal(TailorJobEventType.ManualRetryRequested, job.History[^1].Type);
    }

    [Fact]
    public void Cancellation_IsIdempotentRecoverableAndConfirmable()
    {
        var job = CreateJob();
        job.Queue(Epoch);
        job.Start(Epoch);
        job.ScheduleRetry("busy", Epoch.AddHours(1), Epoch.AddSeconds(1));
        var requestedAt = Epoch.AddSeconds(2);

        Assert.True(job.RequestCancellation("  no longer needed  ", requestedAt));
        Assert.False(job.RequestCancellation("different", requestedAt.AddSeconds(1)));
        Assert.Equal("no longer needed", job.CancellationReason);
        Assert.Equal(requestedAt, job.CancellationRequestedAtUtc);
        Assert.Equal(requestedAt, job.NextAttemptAtUtc);

        job.ScheduleCancellationRetry("  cancellation endpoint unavailable  ", Epoch, requestedAt.AddSeconds(2));
        Assert.Equal(requestedAt.AddSeconds(2), job.NextAttemptAtUtc);
        Assert.Equal("cancel", job.History[^1].Details!["operation"]);

        var restartedAt = requestedAt.AddMinutes(1);
        Assert.True(job.RecoverAfterRestart(restartedAt));
        Assert.Equal(TailorJobStatus.CancellationRequested, job.Status);
        Assert.Equal(restartedAt, job.NextAttemptAtUtc);

        job.ConfirmCancellation(restartedAt.AddSeconds(1));
        Assert.Equal(TailorJobStatus.Cancelled, job.Status);
        Assert.True(job.IsTerminal);
        Assert.Null(job.NextAttemptAtUtc);
        Assert.False(job.RequestCancellation(null, restartedAt.AddSeconds(2)));
    }

    [Fact]
    public void CompletionCanWinRaceAfterCancellationWasRequested()
    {
        var job = CreateJob();
        job.Queue(Epoch);
        job.Start(Epoch);
        job.RequestCancellation(null, Epoch.AddSeconds(1));

        job.Complete(Resume(), Artifact(Epoch.AddSeconds(2)), Epoch.AddSeconds(2));

        Assert.Equal(TailorJobStatus.Completed, job.Status);
        Assert.Equal("user_cancelled", job.CancellationReason);
        Assert.NotNull(job.Artifact);
    }

    [Fact]
    public void RecoverAfterRestart_MakesRunningWorkImmediatelyRetryable()
    {
        var job = CreateJob();
        job.Queue(Epoch);
        job.Start(Epoch);
        var restartedAt = Epoch.AddMinutes(5);

        Assert.True(job.RecoverAfterRestart(restartedAt));

        Assert.Equal(TailorJobStatus.Retrying, job.Status);
        Assert.Equal("retry_wait", job.Stage);
        Assert.Equal(restartedAt, job.NextAttemptAtUtc);
        Assert.Contains("process restart", job.LastError);
        Assert.Equal(TailorJobEventType.RecoveredAfterRestart, job.History[^1].Type);
        job.Start(restartedAt);
        Assert.Equal(2, job.Attempt);
    }

    [Fact]
    public void RecoverAfterRestart_RetainsFutureRetryDeadline()
    {
        var job = CreateJob();
        job.Queue(Epoch);
        job.Start(Epoch);
        var due = Epoch.AddHours(1);
        job.ScheduleRetry("busy", due, Epoch.AddSeconds(1));

        Assert.True(job.RecoverAfterRestart(Epoch.AddMinutes(2)));

        Assert.Equal(TailorJobStatus.Retrying, job.Status);
        Assert.Equal(due, job.NextAttemptAtUtc);
        Assert.Equal("Scheduled retry recovered after restart.", job.Message);
    }

    [Theory]
    [InlineData(TailorJobStatus.Completed)]
    [InlineData(TailorJobStatus.Failed)]
    [InlineData(TailorJobStatus.Cancelled)]
    public void RecoverAfterRestart_DoesNothingForTerminalJobs(TailorJobStatus status)
    {
        var state = State(status);
        var job = TailorJob.Restore(state);
        var version = job.Version;
        var updatedAt = job.UpdatedAtUtc;
        var history = job.History.ToArray();

        Assert.False(job.RecoverAfterRestart(Epoch.AddDays(1)));
        Assert.Equal(status, job.Status);
        Assert.Equal(version, job.Version);
        Assert.Equal(updatedAt, job.UpdatedAtUtc);
        Assert.Equal(history, job.History);
    }

    [Fact]
    public void InvalidTransitionsAndProgressBoundariesAreRejectedWithoutEvents()
    {
        var job = CreateJob();
        var initialVersion = job.Version;

        Assert.Throws<InvalidOperationException>(() => job.Start(Epoch));
        Assert.Throws<InvalidOperationException>(() => job.ReportProgress(1, "stage", null, Epoch));
        Assert.Throws<InvalidOperationException>(() => job.RequestManualRetry(Epoch));
        Assert.Equal(initialVersion, job.Version);

        job.Queue(Epoch);
        job.Start(Epoch);
        var runningVersion = job.Version;
        Assert.Throws<ArgumentOutOfRangeException>(() => job.ReportProgress(-1, "stage", null, Epoch));
        Assert.Throws<ArgumentOutOfRangeException>(() => job.ReportProgress(101, "stage", null, Epoch));
        Assert.Throws<ArgumentException>(() => job.ReportProgress(50, " ", null, Epoch));
        Assert.Equal(runningVersion, job.Version);
    }

    [Fact]
    public void Restore_SortsHistoryClampsProgressAndContinuesSequence()
    {
        var state = State(TailorJobStatus.Queued) with
        {
            Progress = 500,
            History =
            [
                new(9, Epoch.AddSeconds(1), TailorJobEventType.Queued, TailorJobStatus.Queued, "queued"),
                new(4, Epoch, TailorJobEventType.Accepted, TailorJobStatus.Accepted, "accepted")
            ],
            Version = 9
        };
        var job = TailorJob.Restore(state);

        Assert.Equal(100, job.Progress);
        Assert.Equal([4L, 9L], job.History.Select(entry => entry.Sequence));
        job.RecoverAfterRestart(Epoch.AddMinutes(1));
        Assert.Equal(10, job.History[^1].Sequence);
        Assert.Equal(10, job.Version);
    }

    [Fact]
    public void Identity_NormalizesUnicodeCaseAndWhitespaceButKeepsDifferentRolesSeparate()
    {
        var first = TailorJobIdentity.CreateKey("  Acme\u00A0Corp ", "Senior   Engineer");
        var same = TailorJobIdentity.CreateKey("ACME CORP", "senior engineer");
        var different = TailorJobIdentity.CreateKey("Acme Corp", "Staff Engineer");

        Assert.Equal(first, same);
        Assert.NotEqual(first, different);
    }

    [Fact]
    public void Identity_KeepsDifferentCandidatesSeparate()
    {
        var hunter = TailorJobIdentity.CreateKey(
            "profile",
            "Hunter Galarneau",
            "Acme Corp",
            "Engineer");
        var brandon = TailorJobIdentity.CreateKey(
            "profile",
            "Brandon Rossler",
            "Acme Corp",
            "Engineer");

        Assert.NotEqual(hunter, brandon);
    }

    [Fact]
    public void ReplaceSubmission_ResetsActiveWorkAndPreservesStableRowIdentity()
    {
        var job = CreateJob();
        job.Queue(Epoch);
        job.Start(Epoch.AddSeconds(1));
        job.ReportProgress(70, "streaming", "Almost done", Epoch.AddSeconds(2));
        var oldJobId = job.Id;
        var oldRequestId = job.CurrentRequestId;
        var replacementRequestId = Guid.NewGuid();
        var replacement = job.Input with
        {
            JobUrl = new Uri("https://jobs.example.test/new"),
            JobDescription = new string('n', 250)
        };

        job.ReplaceSubmission(
            replacement,
            "replacement-key",
            replacementRequestId,
            maxAttempts: 7,
            Epoch.AddSeconds(3));

        Assert.Equal(oldJobId, job.Id);
        Assert.NotEqual(oldRequestId, job.CurrentRequestId);
        Assert.Equal(replacementRequestId, job.CurrentRequestId);
        Assert.Equal(2, job.SubmissionRevision);
        Assert.Equal(TailorJobStatus.Queued, job.Status);
        Assert.Equal(0, job.Attempt);
        Assert.Equal(0, job.Progress);
        Assert.Equal(7, job.MaxAttempts);
        Assert.Null(job.Resume);
        Assert.Null(job.Artifact);
        Assert.Equal(TailorJobEventType.SubmissionReplaced, job.History[^1].Type);
    }

    private static TailorJob CreateJob(string idempotencyKey = "stable-key", int maxAttempts = 5) =>
        TailorJob.Create(
            new TailorJobInput(
                new Uri("https://jobs.example.test/123"),
                "Example Corp",
                "Senior Engineer",
                new string('x', 200)),
            idempotencyKey,
            Epoch,
            maxAttempts,
            JobId);

    private static ResumeDocument Resume() => new()
    {
        Name = "Ada Lovelace",
        Experience = [new ResumeExperience { Role = "Engineer" }]
    };

    private static TailorArtifact Artifact(DateTimeOffset createdAt) => new(
        "resume.pdf",
        @"C:\artifacts\resume.pdf",
        "application/pdf",
        1234,
        new string('a', 64),
        createdAt);

    private static TailorJobState State(TailorJobStatus status) => new(
        JobId,
        "stable-key",
        new TailorJobInput(new Uri("https://jobs.example.test/123"), "Example", "Engineer", new string('x', 200)),
        status,
        Attempt: 1,
        RetryCycle: 0,
        MaxAttempts: 3,
        Progress: status == TailorJobStatus.Completed ? 100 : 10,
        Stage: status.ToString().ToLowerInvariant(),
        Message: status.ToString(),
        LastError: status == TailorJobStatus.Failed ? "failed" : null,
        NextAttemptAtUtc: null,
        CancellationRequestedAtUtc: null,
        CancellationReason: null,
        CreatedAtUtc: Epoch,
        UpdatedAtUtc: Epoch,
        StartedAtUtc: Epoch,
        FinishedAtUtc: status.IsTerminal() ? Epoch : null,
        Resume: status == TailorJobStatus.Completed ? Resume() : null,
        Artifact: status == TailorJobStatus.Completed ? Artifact(Epoch) : null,
        Version: 0,
        History: []);
}
