using RorexAutoResume.Core.Domain;
using RorexAutoResume.Core.Models;

namespace RorexAutoResume.Core.Abstractions;

public enum TailorSubmissionDisposition
{
    Created,
    Replayed,
    Replaced,
    Superseded
}

public sealed record TailorSubmissionResult(
    TailorJob Job,
    Guid RequestId,
    long Revision,
    TailorSubmissionDisposition Disposition);

public sealed record TailorSubmissionResolution(
    TailorJob Job,
    Guid RequestId,
    long Revision,
    bool IsCurrent);

public interface ITailorJobRepository
{
    Task<TailorJob?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    Task<TailorJob?> FindByIdempotencyKeyAsync(
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TailorJob>> GetPendingAsync(
        DateTimeOffset dueAtOrBeforeUtc,
        int maximumCount,
        CancellationToken cancellationToken = default);

    Task AddAsync(TailorJob job, CancellationToken cancellationToken = default);

    Task<TailorSubmissionResult> SubmitLatestAsync(
        TailorJobInput input,
        string idempotencyKey,
        DateTimeOffset now,
        int maxAttempts,
        CancellationToken cancellationToken = default);

    Task<TailorSubmissionResult> SubmitLatestResumeAsync(
        TailorJobInput input,
        ResumeDocument resume,
        string idempotencyKey,
        DateTimeOffset now,
        int maxAttempts,
        CancellationToken cancellationToken = default);

    Task<TailorSubmissionResolution?> ResolveRequestAsync(
        Guid requestId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists the aggregate only if its stored version equals expectedVersion.
    /// Implementations should throw a concurrency exception on a mismatch.
    /// </summary>
    Task SaveAsync(
        TailorJob job,
        long expectedVersion,
        CancellationToken cancellationToken = default);
}

public sealed record WorkerProgress(int Percent, string Stage, string? Message = null);

public sealed record TailorWorkerRequest(
    Guid JobId,
    Guid RequestId,
    TailorJobInput Input,
    int Attempt,
    int RetryCycle);

public sealed record TailorWorkerResult(
    ResumeDocument Resume,
    string? RawResponse = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

public interface ITailorWorker
{
    Task<TailorWorkerResult> ExecuteAsync(
        TailorWorkerRequest request,
        IProgress<WorkerProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Signals an account-wide ChatGPT limit. Dispatchers must pause every worker,
/// not merely retry the job that observed the limit.
/// </summary>
public sealed class TailorWorkerThrottleException : InvalidOperationException
{
    public TailorWorkerThrottleException(
        string message,
        TimeSpan suggestedCooldown,
        string? reason = null)
        : base(message)
    {
        if (suggestedCooldown <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(suggestedCooldown));
        }

        SuggestedCooldown = suggestedCooldown;
        Reason = reason;
    }

    public TimeSpan SuggestedCooldown { get; }
    public string? Reason { get; }
}

/// <summary>
/// Signals that unattended retries cannot succeed until the shared browser
/// session is signed in again.
/// </summary>
public sealed class TailorWorkerLoginRequiredException(string message)
    : InvalidOperationException(message);

/// <summary>
/// The worker cannot run as configured (for example, the Codex CLI executable
/// is missing or the selected model is not available). Retrying the same job
/// cannot succeed until Settings change.
/// </summary>
public sealed class TailorWorkerConfigurationException(string message)
    : InvalidOperationException(message);

/// <summary>
/// ChatGPT returned a company name wrapped in square brackets. Another
/// generation can return that company without brackets, so the job is retried.
/// </summary>
public sealed class TailorWorkerBracketedCompanyException : InvalidOperationException
{
    public TailorWorkerBracketedCompanyException(string message, string? parserError = null)
        : base(message)
    {
        ParserError = parserError;
    }

    public string? ParserError { get; }
}

public sealed record ArtifactGenerationRequest(
    Guid JobId,
    string Company,
    string Title,
    ResumeDocument Resume,
    string LegalName = "");

public sealed record GeneratedArtifact(
    string FileName,
    string MimeType,
    ReadOnlyMemory<byte> Content);

public interface IResumeArtifactGenerator
{
    Task<GeneratedArtifact> GenerateAsync(
        ArtifactGenerationRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Secure token persistence boundary. Tokens intentionally do not live in
/// application settings or job records.
/// </summary>
public interface ITokenStore
{
    Task<string?> GetAsync(string name, CancellationToken cancellationToken = default);
    Task SetAsync(string name, string token, CancellationToken cancellationToken = default);
    Task DeleteAsync(string name, CancellationToken cancellationToken = default);
}

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public static SystemClock Instance { get; } = new();

    private SystemClock()
    {
    }

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
