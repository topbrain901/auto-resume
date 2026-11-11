using System.Text.Json.Serialization;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Core.Models;

namespace RorexAutoResume.Core.Contracts;

public sealed record SubmitTailorJobRequest
{
    [JsonPropertyName("clientInstanceId")]
    public string? ClientInstanceId { get; init; }

    [JsonPropertyName("legalName")]
    public string LegalName { get; init; } = string.Empty;

    [JsonPropertyName("jobUrl")]
    public string JobUrl { get; init; } = string.Empty;

    [JsonPropertyName("company")]
    public string Company { get; init; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; init; } = string.Empty;

    [JsonPropertyName("jobDescription")]
    public string JobDescription { get; init; } = string.Empty;

    [JsonPropertyName("jobMetadata")]
    public IReadOnlyDictionary<string, string> JobMetadata { get; init; } =
        new Dictionary<string, string>();
}

public sealed record SubmitTailorJobResponse
{
    [JsonPropertyName("clientInstanceId")]
    public string ClientInstanceId { get; init; } = string.Empty;

    [JsonPropertyName("requestId")]
    public string RequestId { get; init; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; init; } = string.Empty;

    [JsonPropertyName("progress")]
    public int Progress { get; init; }

    [JsonPropertyName("stage")]
    public string Stage { get; init; } = string.Empty;

    [JsonPropertyName("message")]
    public string Message { get; init; } = string.Empty;

    [JsonPropertyName("pdfAvailable")]
    public bool PdfAvailable { get; init; }

    [JsonPropertyName("resultGenerated")]
    public bool ResultGenerated { get; init; }

    [JsonPropertyName("identityKey")]
    public string IdentityKey { get; init; } = string.Empty;

    [JsonPropertyName("submissionRevision")]
    public long SubmissionRevision { get; init; }

    [JsonPropertyName("replaced")]
    public bool Replaced { get; init; }

    [JsonPropertyName("createdAtUtc")]
    public DateTimeOffset CreatedAtUtc { get; init; }

    [JsonPropertyName("updatedAtUtc")]
    public DateTimeOffset UpdatedAtUtc { get; init; }

    [JsonPropertyName("submittedAtUtc")]
    public DateTimeOffset SubmittedAtUtc { get; init; }

    public static SubmitTailorJobResponse FromJob(
        TailorJob job,
        Guid? requestId = null,
        bool replaced = false)
    {
        ArgumentNullException.ThrowIfNull(job);
        return new SubmitTailorJobResponse
        {
            ClientInstanceId = job.Input.ClientInstanceId,
            RequestId = (requestId ?? job.CurrentRequestId).ToString("D"),
            Status = TailorStatusNames.ToWireValue(job.Status),
            Progress = job.Progress,
            Stage = job.Stage,
            Message = job.Message,
            PdfAvailable = job.Artifact is not null,
            ResultGenerated = job.Resume is not null,
            IdentityKey = job.IdentityKey,
            SubmissionRevision = job.SubmissionRevision,
            Replaced = replaced,
            CreatedAtUtc = job.CreatedAtUtc,
            UpdatedAtUtc = job.UpdatedAtUtc,
            SubmittedAtUtc = job.SubmittedAtUtc
        };
    }
}

public sealed record TailorJobStatusResponse
{
    [JsonPropertyName("clientInstanceId")]
    public string ClientInstanceId { get; init; } = string.Empty;

    [JsonPropertyName("requestId")]
    public string RequestId { get; init; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; init; } = string.Empty;

    [JsonPropertyName("progress")]
    public int Progress { get; init; }

    [JsonPropertyName("stage")]
    public string Stage { get; init; } = string.Empty;

    [JsonPropertyName("message")]
    public string Message { get; init; } = string.Empty;

    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }

    [JsonPropertyName("attempt")]
    public int Attempt { get; init; }

    [JsonPropertyName("maxAttempts")]
    public int MaxAttempts { get; init; }

    [JsonPropertyName("nextAttemptAtUtc")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? NextAttemptAtUtc { get; init; }

    [JsonPropertyName("cancellationRequested")]
    public bool CancellationRequested { get; init; }

    [JsonPropertyName("pdfAvailable")]
    public bool PdfAvailable { get; init; }

    [JsonPropertyName("resultGenerated")]
    public bool ResultGenerated { get; init; }

    [JsonPropertyName("identityKey")]
    public string IdentityKey { get; init; } = string.Empty;

    [JsonPropertyName("submissionRevision")]
    public long SubmissionRevision { get; init; }

    [JsonPropertyName("artifact")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TailorArtifactDto? Artifact { get; init; }

    [JsonPropertyName("createdAtUtc")]
    public DateTimeOffset CreatedAtUtc { get; init; }

    [JsonPropertyName("updatedAtUtc")]
    public DateTimeOffset UpdatedAtUtc { get; init; }

    [JsonPropertyName("finishedAtUtc")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? FinishedAtUtc { get; init; }

    [JsonPropertyName("submittedAtUtc")]
    public DateTimeOffset SubmittedAtUtc { get; init; }

    public static TailorJobStatusResponse FromJob(TailorJob job, Guid? requestId = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        return new TailorJobStatusResponse
        {
            ClientInstanceId = job.Input.ClientInstanceId,
            RequestId = (requestId ?? job.CurrentRequestId).ToString("D"),
            Status = TailorStatusNames.ToWireValue(job.Status),
            Progress = job.Progress,
            Stage = job.Stage,
            Message = job.Message,
            Error = job.LastError,
            Attempt = job.Attempt,
            MaxAttempts = job.MaxAttempts,
            NextAttemptAtUtc = job.NextAttemptAtUtc,
            CancellationRequested = job.IsCancellationRequested,
            PdfAvailable = job.Artifact is not null,
            ResultGenerated = job.Resume is not null,
            IdentityKey = job.IdentityKey,
            SubmissionRevision = job.SubmissionRevision,
            Artifact = job.Artifact is null ? null : TailorArtifactDto.FromDomain(job.Artifact),
            CreatedAtUtc = job.CreatedAtUtc,
            UpdatedAtUtc = job.UpdatedAtUtc,
            FinishedAtUtc = job.FinishedAtUtc,
            SubmittedAtUtc = job.SubmittedAtUtc
        };
    }
}

public sealed record TailorArtifactDto
{
    [JsonPropertyName("filename")]
    public string Filename { get; init; } = string.Empty;

    [JsonPropertyName("mimeType")]
    public string MimeType { get; init; } = string.Empty;

    [JsonPropertyName("byteLength")]
    public long ByteLength { get; init; }

    [JsonPropertyName("sha256")]
    public string Sha256 { get; init; } = string.Empty;

    public static TailorArtifactDto FromDomain(TailorArtifact artifact) => new()
    {
        Filename = artifact.FileName,
        MimeType = artifact.MimeType,
        ByteLength = artifact.ByteLength,
        Sha256 = artifact.Sha256
    };
}

public sealed record TailorRecoveryResponse
{
    [JsonPropertyName("clientInstanceId")]
    public string ClientInstanceId { get; init; } = string.Empty;

    [JsonPropertyName("requestId")]
    public string RequestId { get; init; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; init; } = string.Empty;

    [JsonPropertyName("jobUrl")]
    public string JobUrl { get; init; } = string.Empty;

    [JsonPropertyName("legalName")]
    public string LegalName { get; init; } = string.Empty;

    [JsonPropertyName("company")]
    public string Company { get; init; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; init; } = string.Empty;

    [JsonPropertyName("jobDescription")]
    public string JobDescription { get; init; } = string.Empty;

    [JsonPropertyName("jobMetadata")]
    public IReadOnlyDictionary<string, string> JobMetadata { get; init; } =
        new Dictionary<string, string>();

    [JsonPropertyName("resume")]
    public ResumeDocument Resume { get; init; } = new();

    [JsonPropertyName("artifact")]
    public TailorArtifactDto Artifact { get; init; } = new();

    [JsonPropertyName("updatedAtUtc")]
    public DateTimeOffset UpdatedAtUtc { get; init; }

    [JsonPropertyName("finishedAtUtc")]
    public DateTimeOffset? FinishedAtUtc { get; init; }

    public static TailorRecoveryResponse FromJob(TailorJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.Status != TailorJobStatus.Completed || job.Resume is null || job.Artifact is null)
        {
            throw new ArgumentException("A completed job with a resume artifact is required.", nameof(job));
        }

        return new TailorRecoveryResponse
        {
            ClientInstanceId = job.Input.ClientInstanceId,
            RequestId = job.CurrentRequestId.ToString("D"),
            Status = TailorStatusNames.ToWireValue(job.Status),
            JobUrl = job.Input.JobUrl.AbsoluteUri,
            LegalName = job.Input.LegalName,
            Company = job.Input.Company,
            Title = job.Input.Title,
            JobDescription = job.Input.JobDescription,
            JobMetadata = job.Input.Metadata ?? new Dictionary<string, string>(),
            Resume = job.Resume,
            Artifact = TailorArtifactDto.FromDomain(job.Artifact),
            UpdatedAtUtc = job.UpdatedAtUtc,
            FinishedAtUtc = job.FinishedAtUtc
        };
    }
}

public sealed record CancelTailorJobRequest
{
    [JsonPropertyName("reason")]
    public string? Reason { get; init; }
}

public static class TailorStatusNames
{
    public static string ToWireValue(TailorJobStatus status) => status switch
    {
        TailorJobStatus.Accepted => "accepted",
        TailorJobStatus.Queued => "queued",
        TailorJobStatus.Running => "running",
        TailorJobStatus.Retrying => "retrying",
        TailorJobStatus.CancellationRequested => "cancellation_requested",
        TailorJobStatus.Completed => "completed",
        TailorJobStatus.Failed => "failed",
        TailorJobStatus.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null)
    };

    public static bool TryParse(string? value, out TailorJobStatus status)
    {
        status = value?.Trim().ToLowerInvariant() switch
        {
            "accepted" => TailorJobStatus.Accepted,
            "queued" => TailorJobStatus.Queued,
            "running" => TailorJobStatus.Running,
            "retrying" => TailorJobStatus.Retrying,
            "cancellation_requested" => TailorJobStatus.CancellationRequested,
            "completed" => TailorJobStatus.Completed,
            "failed" => TailorJobStatus.Failed,
            "cancelled" => TailorJobStatus.Cancelled,
            _ => default
        };

        return value?.Trim().ToLowerInvariant() is
            "accepted" or "queued" or "running" or "retrying" or
            "cancellation_requested" or "completed" or "failed" or "cancelled";
    }
}
