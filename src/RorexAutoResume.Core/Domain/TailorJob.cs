using RorexAutoResume.Core.Models;

namespace RorexAutoResume.Core.Domain;

public enum TailorJobStatus
{
    Accepted,
    Queued,
    Running,
    Retrying,
    CancellationRequested,
    Completed,
    Failed,
    Cancelled
}

public static class TailorJobStatusExtensions
{
    public static bool IsTerminal(this TailorJobStatus status) =>
        status is TailorJobStatus.Completed or TailorJobStatus.Failed or TailorJobStatus.Cancelled;

    public static bool NeedsWorkerAttention(this TailorJobStatus status) =>
        status is TailorJobStatus.Accepted
            or TailorJobStatus.Queued
            or TailorJobStatus.Running
            or TailorJobStatus.Retrying
            or TailorJobStatus.CancellationRequested;
}

public enum TailorJobEventType
{
    Accepted,
    Queued,
    SubmissionReplaced,
    Started,
    ProgressChanged,
    ResumeGenerated,
    ResumeProvided,
    RetryScheduled,
    ManualRetryRequested,
    CancellationRequested,
    CancellationConfirmed,
    Completed,
    Failed,
    RecoveredAfterRestart
}

public sealed record TailorJobEvent(
    long Sequence,
    DateTimeOffset OccurredAtUtc,
    TailorJobEventType Type,
    TailorJobStatus Status,
    string Message,
    IReadOnlyDictionary<string, string>? Details = null);

public sealed record TailorJobInput(
    Uri JobUrl,
    string Company,
    string Title,
    string JobDescription,
    string ClientInstanceId = "",
    string LegalName = "",
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record TailorArtifact(
    string FileName,
    string FullPath,
    string MimeType,
    long ByteLength,
    string Sha256,
    DateTimeOffset CreatedAtUtc);

public sealed record TailorJobState(
    Guid Id,
    string IdempotencyKey,
    TailorJobInput Input,
    TailorJobStatus Status,
    int Attempt,
    int RetryCycle,
    int MaxAttempts,
    int Progress,
    string Stage,
    string Message,
    string? LastError,
    DateTimeOffset? NextAttemptAtUtc,
    DateTimeOffset? CancellationRequestedAtUtc,
    string? CancellationReason,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? FinishedAtUtc,
    ResumeDocument? Resume,
    TailorArtifact? Artifact,
    long Version,
    IReadOnlyList<TailorJobEvent> History,
    string IdentityKey = "",
    Guid CurrentRequestId = default,
    long SubmissionRevision = 1,
    DateTimeOffset? SubmittedAtUtc = null);

/// <summary>
/// Durable aggregate for one tailoring operation. All state transitions are
/// explicit so a repository can safely persist and resume work after restart.
/// </summary>
public sealed class TailorJob
{
    private readonly List<TailorJobEvent> _history;

    private TailorJob(TailorJobState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Id == Guid.Empty)
        {
            throw new ArgumentException("A job id is required.", nameof(state));
        }

        if (string.IsNullOrWhiteSpace(state.IdempotencyKey))
        {
            throw new ArgumentException("An idempotency key is required.", nameof(state));
        }

        if (state.MaxAttempts < 1 || state.Attempt < 0 || state.RetryCycle < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(state), "Attempt counts must be valid.");
        }

        Id = state.Id;
        IdempotencyKey = state.IdempotencyKey;
        Input = state.Input ?? throw new ArgumentException("Job input is required.", nameof(state));
        IdentityKey = string.IsNullOrWhiteSpace(state.IdentityKey)
            ? TailorJobIdentity.CreateKey(
                Input.ClientInstanceId,
                Input.LegalName,
                Input.Company,
                Input.Title)
            : state.IdentityKey;
        CurrentRequestId = state.CurrentRequestId == Guid.Empty ? state.Id : state.CurrentRequestId;
        SubmissionRevision = Math.Max(1, state.SubmissionRevision);
        SubmittedAtUtc = state.SubmittedAtUtc ?? state.CreatedAtUtc;
        Status = state.Status;
        Attempt = state.Attempt;
        RetryCycle = state.RetryCycle;
        MaxAttempts = state.MaxAttempts;
        Progress = Math.Clamp(state.Progress, 0, 100);
        Stage = state.Stage ?? string.Empty;
        Message = state.Message ?? string.Empty;
        LastError = state.LastError;
        NextAttemptAtUtc = state.NextAttemptAtUtc;
        CancellationRequestedAtUtc = state.CancellationRequestedAtUtc;
        CancellationReason = state.CancellationReason;
        CreatedAtUtc = state.CreatedAtUtc;
        UpdatedAtUtc = state.UpdatedAtUtc;
        StartedAtUtc = state.StartedAtUtc;
        FinishedAtUtc = state.FinishedAtUtc;
        Resume = state.Resume;
        Artifact = state.Artifact;
        Version = state.Version;
        _history = state.History?.OrderBy(entry => entry.Sequence).ToList() ?? [];
    }

    public Guid Id { get; }
    public string IdempotencyKey { get; private set; }
    public TailorJobInput Input { get; private set; }
    public string IdentityKey { get; }
    public Guid CurrentRequestId { get; private set; }
    public long SubmissionRevision { get; private set; }
    public DateTimeOffset SubmittedAtUtc { get; private set; }
    public TailorJobStatus Status { get; private set; }
    public int Attempt { get; private set; }
    public int RetryCycle { get; private set; }
    public int MaxAttempts { get; private set; }
    public int Progress { get; private set; }
    public string Stage { get; private set; }
    public string Message { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset? NextAttemptAtUtc { get; private set; }
    public DateTimeOffset? CancellationRequestedAtUtc { get; private set; }
    public string? CancellationReason { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }
    public DateTimeOffset? StartedAtUtc { get; private set; }
    public DateTimeOffset? FinishedAtUtc { get; private set; }
    public ResumeDocument? Resume { get; private set; }
    public TailorArtifact? Artifact { get; private set; }
    public long Version { get; private set; }
    public IReadOnlyList<TailorJobEvent> History => _history.AsReadOnly();
    public bool IsTerminal => Status.IsTerminal();
    public bool IsCancellationRequested => Status == TailorJobStatus.CancellationRequested;
    public bool CanRetryAutomatically => Attempt < MaxAttempts;

    public static TailorJob Create(
        TailorJobInput input,
        string idempotencyKey,
        DateTimeOffset now,
        int maxAttempts = 5,
        Guid? id = null,
        Guid? requestId = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        if (maxAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAttempts));
        }

        var jobId = id ?? Guid.NewGuid();
        var job = new TailorJob(new TailorJobState(
            jobId,
            idempotencyKey.Trim(),
            input,
            TailorJobStatus.Accepted,
            Attempt: 0,
            RetryCycle: 0,
            maxAttempts,
            Progress: 0,
            Stage: "accepted",
            Message: "Tailoring request accepted.",
            LastError: null,
            NextAttemptAtUtc: now,
            CancellationRequestedAtUtc: null,
            CancellationReason: null,
            CreatedAtUtc: now,
            UpdatedAtUtc: now,
            StartedAtUtc: null,
            FinishedAtUtc: null,
            Resume: null,
            Artifact: null,
            Version: 0,
            History: [],
            IdentityKey: TailorJobIdentity.CreateKey(
                input.ClientInstanceId,
                input.LegalName,
                input.Company,
                input.Title),
            CurrentRequestId: requestId ?? jobId,
            SubmissionRevision: 1,
            SubmittedAtUtc: now));

        job.Record(now, TailorJobEventType.Accepted, job.Message);
        return job;
    }

    public static TailorJob Restore(TailorJobState state) => new(state);

    public TailorJobState CaptureState() => new(
        Id,
        IdempotencyKey,
        Input,
        Status,
        Attempt,
        RetryCycle,
        MaxAttempts,
        Progress,
        Stage,
        Message,
        LastError,
        NextAttemptAtUtc,
        CancellationRequestedAtUtc,
        CancellationReason,
        CreatedAtUtc,
        UpdatedAtUtc,
        StartedAtUtc,
        FinishedAtUtc,
        Resume,
        Artifact,
        Version,
        _history.ToArray(),
        IdentityKey,
        CurrentRequestId,
        SubmissionRevision,
        SubmittedAtUtc);

    public void ReplaceSubmission(
        TailorJobInput input,
        string idempotencyKey,
        Guid requestId,
        int maxAttempts,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        if (requestId == Guid.Empty)
        {
            throw new ArgumentException("A request id is required.", nameof(requestId));
        }

        if (maxAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAttempts));
        }

        if (!TailorJobIdentity.CreateKey(
                input.ClientInstanceId,
                input.LegalName,
                input.Company,
                input.Title)
            .Equals(IdentityKey, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "A replacement must have the same candidate, company, and role identity.");
        }

        Input = input;
        IdempotencyKey = idempotencyKey.Trim();
        CurrentRequestId = requestId;
        SubmissionRevision++;
        SubmittedAtUtc = now;
        MaxAttempts = maxAttempts;
        Status = TailorJobStatus.Queued;
        Attempt = 0;
        RetryCycle++;
        Progress = 0;
        Stage = "queued";
        Message = "A newer matching submission replaced the previous job.";
        LastError = null;
        NextAttemptAtUtc = now;
        CancellationRequestedAtUtc = null;
        CancellationReason = null;
        StartedAtUtc = null;
        FinishedAtUtc = null;
        Resume = null;
        Artifact = null;
        Record(now, TailorJobEventType.SubmissionReplaced, Message, new Dictionary<string, string>
        {
            ["requestId"] = requestId.ToString("D"),
            ["revision"] = SubmissionRevision.ToString()
        });
    }

    public void Queue(DateTimeOffset now, string message = "Tailoring request queued.")
    {
        EnsureStatus(TailorJobStatus.Accepted);
        Status = TailorJobStatus.Queued;
        Stage = "queued";
        Message = message;
        NextAttemptAtUtc = now;
        Record(now, TailorJobEventType.Queued, message);
    }

    public void ProvideResume(ResumeDocument resume, DateTimeOffset now)
    {
        EnsureStatus(TailorJobStatus.Queued);
        ArgumentNullException.ThrowIfNull(resume);
        Resume = resume;
        Artifact = null;
        Message = "Validated resume JSON was provided manually; queued for document generation.";
        Record(now, TailorJobEventType.ResumeProvided, Message);
    }

    public void Start(DateTimeOffset now)
    {
        EnsureStatus(TailorJobStatus.Queued, TailorJobStatus.Retrying);
        if (Status == TailorJobStatus.Retrying && NextAttemptAtUtc is { } due && due > now)
        {
            throw new InvalidOperationException($"The retry is not due until {due:O}.");
        }

        Status = TailorJobStatus.Running;
        Attempt++;
        Progress = 0;
        Stage = "running";
        Message = $"Tailoring attempt {Attempt} started.";
        LastError = null;
        NextAttemptAtUtc = null;
        StartedAtUtc ??= now;
        Record(now, TailorJobEventType.Started, Message);
    }

    public void ReportProgress(int progress, string stage, string? message, DateTimeOffset now)
    {
        EnsureStatus(TailorJobStatus.Running);
        if (progress is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(progress));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(stage);
        Progress = progress;
        Stage = stage.Trim();
        Message = string.IsNullOrWhiteSpace(message) ? Message : message.Trim();
        Record(now, TailorJobEventType.ProgressChanged, Message);
    }

    public void ScheduleRetry(string error, DateTimeOffset retryAtUtc, DateTimeOffset now)
    {
        EnsureStatus(TailorJobStatus.Running, TailorJobStatus.Queued);
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        if (!CanRetryAutomatically)
        {
            Fail(error, now);
            return;
        }

        Status = TailorJobStatus.Retrying;
        Stage = "retry_wait";
        LastError = error.Trim();
        NextAttemptAtUtc = retryAtUtc < now ? now : retryAtUtc;
        Message = $"Temporary failure; retry scheduled for {NextAttemptAtUtc:O}.";
        Record(now, TailorJobEventType.RetryScheduled, Message, new Dictionary<string, string>
        {
            ["attempt"] = Attempt.ToString(),
            ["error"] = LastError
        });
    }

    public bool RequestCancellation(string? reason, DateTimeOffset now)
    {
        if (Status.IsTerminal() || Status == TailorJobStatus.CancellationRequested)
        {
            return false;
        }

        Status = TailorJobStatus.CancellationRequested;
        Stage = "cancelling";
        Message = "Cancellation requested.";
        CancellationRequestedAtUtc = now;
        CancellationReason = string.IsNullOrWhiteSpace(reason) ? "user_cancelled" : reason.Trim();
        NextAttemptAtUtc = now;
        Record(now, TailorJobEventType.CancellationRequested, Message, new Dictionary<string, string>
        {
            ["reason"] = CancellationReason
        });
        return true;
    }

    public void ScheduleCancellationRetry(string error, DateTimeOffset retryAtUtc, DateTimeOffset now)
    {
        EnsureStatus(TailorJobStatus.CancellationRequested);
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        LastError = error.Trim();
        NextAttemptAtUtc = retryAtUtc < now ? now : retryAtUtc;
        Message = $"Cancellation is pending; retry scheduled for {NextAttemptAtUtc:O}.";
        Record(now, TailorJobEventType.RetryScheduled, Message, new Dictionary<string, string>
        {
            ["operation"] = "cancel",
            ["error"] = LastError
        });
    }

    public void ConfirmCancellation(DateTimeOffset now, string message = "Cancellation confirmed.")
    {
        EnsureStatus(TailorJobStatus.CancellationRequested);
        Status = TailorJobStatus.Cancelled;
        Stage = "cancelled";
        Message = message;
        NextAttemptAtUtc = null;
        FinishedAtUtc = now;
        Record(now, TailorJobEventType.CancellationConfirmed, message);
    }

    /// <summary>
    /// Applies a user retry to a terminal or cancellation-pending job. The retry cycle gets a fresh
    /// automatic-attempt budget while retaining the same durable job identity.
    /// </summary>
    public void RequestManualRetry(DateTimeOffset now)
    {
        EnsureStatus(
            TailorJobStatus.CancellationRequested,
            TailorJobStatus.Completed,
            TailorJobStatus.Failed,
            TailorJobStatus.Cancelled);
        var reuseValidatedResume =
            Status != TailorJobStatus.Completed &&
            Resume is not null;
        Status = TailorJobStatus.Queued;
        Attempt = 0;
        RetryCycle++;
        Progress = 0;
        Stage = "queued";
        Message = reuseValidatedResume
            ? "Manual artifact retry requested; the validated resume will be reused."
            : "Manual retry requested.";
        LastError = null;
        NextAttemptAtUtc = now;
        CancellationRequestedAtUtc = null;
        CancellationReason = null;
        FinishedAtUtc = null;
        if (!reuseValidatedResume)
        {
            Resume = null;
        }

        Artifact = null;
        Record(
            now,
            TailorJobEventType.ManualRetryRequested,
            Message,
            new Dictionary<string, string>
            {
                ["reuseValidatedResume"] = reuseValidatedResume.ToString()
            });
    }

    public void Complete(
        ResumeDocument resume,
        TailorArtifact artifact,
        DateTimeOffset now,
        string message = "Tailored resume completed.")
    {
        EnsureStatus(TailorJobStatus.Running, TailorJobStatus.CancellationRequested);
        ArgumentNullException.ThrowIfNull(resume);
        ArgumentNullException.ThrowIfNull(artifact);
        Status = TailorJobStatus.Completed;
        Progress = 100;
        Stage = "completed";
        Message = message;
        LastError = null;
        NextAttemptAtUtc = null;
        Resume = resume;
        Artifact = artifact;
        FinishedAtUtc = now;
        Record(now, TailorJobEventType.Completed, message);
    }

    public void RecordGeneratedResume(ResumeDocument resume, DateTimeOffset now)
    {
        EnsureStatus(TailorJobStatus.Running);
        ArgumentNullException.ThrowIfNull(resume);
        Resume = resume;
        Progress = Math.Max(Progress, 95);
        Stage = "artifact_generation";
        Message = "Resume JSON validated; generating local documents.";
        LastError = null;
        Record(now, TailorJobEventType.ResumeGenerated, Message);
    }

    public void Fail(string error, DateTimeOffset now)
    {
        if (Status.IsTerminal())
        {
            throw new InvalidOperationException($"A {Status} job cannot fail.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        Status = TailorJobStatus.Failed;
        Stage = "failed";
        LastError = error.Trim();
        Message = LastError;
        NextAttemptAtUtc = null;
        FinishedAtUtc = now;
        Record(now, TailorJobEventType.Failed, Message);
    }

    /// <summary>
    /// Converts interrupted in-process work into durable work. Future retry
    /// deadlines are retained; running work is made immediately retryable.
    /// </summary>
    public bool RecoverAfterRestart(DateTimeOffset now)
    {
        if (!Status.NeedsWorkerAttention())
        {
            return false;
        }

        switch (Status)
        {
            case TailorJobStatus.Accepted:
                Status = TailorJobStatus.Queued;
                Stage = "queued";
                NextAttemptAtUtc = now;
                Message = "Accepted request recovered after restart.";
                break;
            case TailorJobStatus.Running:
                Status = TailorJobStatus.Retrying;
                Stage = "retry_wait";
                LastError = "Worker execution was interrupted by a process restart.";
                NextAttemptAtUtc = now;
                Message = "Interrupted work recovered for retry.";
                break;
            case TailorJobStatus.CancellationRequested:
                NextAttemptAtUtc = now;
                Message = "Pending cancellation recovered after restart.";
                break;
            case TailorJobStatus.Queued:
                NextAttemptAtUtc ??= now;
                Message = "Queued request recovered after restart.";
                break;
            case TailorJobStatus.Retrying:
                Message = "Scheduled retry recovered after restart.";
                break;
        }

        Record(now, TailorJobEventType.RecoveredAfterRestart, Message);
        return true;
    }

    private void EnsureStatus(params TailorJobStatus[] allowed)
    {
        if (!allowed.Contains(Status))
        {
            throw new InvalidOperationException(
                $"Cannot perform this transition while the job is {Status}. Expected: {string.Join(", ", allowed)}.");
        }
    }

    private void Record(
        DateTimeOffset now,
        TailorJobEventType type,
        string message,
        IReadOnlyDictionary<string, string>? details = null)
    {
        Version++;
        UpdatedAtUtc = now;
        var sequence = _history.Count == 0 ? 1 : _history[^1].Sequence + 1;
        _history.Add(new TailorJobEvent(sequence, now, type, Status, message, details));
    }
}
