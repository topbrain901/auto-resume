using System.Text;
using System.Text.Json.Serialization;
using RorexAutoResume.Core.Configuration;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Infrastructure.Artifacts;

namespace RorexAutoResume.Infrastructure.Persistence;

public sealed class TailorJobConcurrencyException : Exception
{
    public TailorJobConcurrencyException(Guid jobId, long expectedVersion, long? actualVersion)
        : base($"Job '{jobId:D}' changed concurrently (expected version {expectedVersion}, actual version {actualVersion?.ToString() ?? "missing"}).")
    {
        JobId = jobId;
        ExpectedVersion = expectedVersion;
        ActualVersion = actualVersion;
    }

    public Guid JobId { get; }
    public long ExpectedVersion { get; }
    public long? ActualVersion { get; }
}

public sealed class DuplicateIdempotencyKeyException : Exception
{
    public DuplicateIdempotencyKeyException(string idempotencyKey, Exception? innerException = null)
        : base("The idempotency key is already in use.", innerException) =>
        IdempotencyKey = idempotencyKey;

    public string IdempotencyKey { get; }
}

public sealed record TailorJobQuery(
    IReadOnlyCollection<TailorJobStatus>? Statuses = null,
    int Offset = 0,
    int Limit = 100,
    bool NewestFirst = true);

public sealed record TailorJobSearchQuery(
    string JobDescription = "",
    string Company = "",
    string Title = "",
    int Limit = 500);

public interface ITailorJobQueryRepository
{
    Task<TailorJob?> FindLatestCompletedAsync(
        Uri? jobUrl,
        string? identityKey,
        string? clientInstanceId,
        string? legalName,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TailorJob>> ListAsync(
        TailorJobQuery query,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TailorJob>> SearchAsync(
        TailorJobSearchQuery query,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<TailorJobStatus, int>> CountByStatusAsync(
        CancellationToken cancellationToken = default);
}

public interface ITailorJobMaintenanceRepository
{
    Task<int> DeleteTerminalAsync(
        IReadOnlyCollection<Guid> jobIds,
        CancellationToken cancellationToken = default);
}

public interface IAutoResumeSettingsStore
{
    Task<AutoResumeSettings?> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(AutoResumeSettings settings, CancellationToken cancellationToken = default);
}

/// <summary>
/// Settings missing from Core because they belong to desktop/infrastructure
/// composition rather than the domain state machine.
/// </summary>
public sealed record InfrastructureAppSettings
{
    public required AutoResumeSettings Runtime { get; init; }
    public string ChatGptProjectUrl { get; init; } = string.Empty;
    public IReadOnlyList<CandidateProjectSettings> CandidateProjects { get; init; } = [];
    public string SharedWebViewUserDataDirectory { get; init; } = string.Empty;
    public string LibreOfficeExecutablePath { get; init; } = string.Empty;
    public string ScreenshotDirectory { get; init; } = string.Empty;
    public bool ArtifactDirectoryConfirmed { get; init; }
    public GlobalProxySettings Proxy { get; init; } = new();
    public CodexCliSettings Codex { get; init; } = new();
}

/// <summary>
/// Where a candidate's resume JSON comes from.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ResumeJsonSource>))]
public enum ResumeJsonSource
{
    /// <summary>The embedded ChatGPT browser and the candidate's ChatGPT project.</summary>
    ChatGpt,

    /// <summary>The local Codex CLI (<c>codex exec</c>) with the candidate's own prompt.</summary>
    CodexCli
}

public sealed record CandidateProjectSettings
{
    public string LegalName { get; init; } = string.Empty;
    public ResumeJsonSource ResumeSource { get; init; } = ResumeJsonSource.ChatGpt;
    public string ChatGptProjectUrl { get; init; } = string.Empty;

    /// <summary>
    /// Instructions sent to Codex CLI with every job description. Required when
    /// <see cref="ResumeSource"/> is <see cref="ResumeJsonSource.CodexCli"/>.
    /// </summary>
    public string CodexPrompt { get; init; } = string.Empty;

    public string ArtifactDirectory { get; init; } = string.Empty;
    public ResumeAppearance? Appearance { get; init; }
}

public sealed record CodexCliSettings
{
    /// <summary>codex, or a full path to codex.exe / codex.cmd.</summary>
    public string ExecutablePath { get; init; } = "codex";

    /// <summary>Passed as <c>--model</c>. Blank uses the model in ~/.codex/config.toml.</summary>
    public string Model { get; init; } = string.Empty;

    /// <summary>
    /// Passed as <c>-c model_reasoning_effort=…</c> (low, medium, high, xhigh, max).
    /// Blank uses the value in ~/.codex/config.toml.
    /// </summary>
    public string ReasoningEffort { get; init; } = string.Empty;
}

public static class CandidateProjectRouting
{
    public static string Resolve(
        IEnumerable<CandidateProjectSettings> projects,
        string? legalName)
    {
        var match = RequireCandidate(projects, legalName);
        if (string.IsNullOrWhiteSpace(match.ChatGptProjectUrl))
        {
            throw new InvalidOperationException(
                $"No ChatGPT project URL is configured for Legal Name '{legalName?.Trim()}'. " +
                "Add it in Settings or switch the candidate to Codex CLI.");
        }

        return match.ChatGptProjectUrl;
    }

    public static ResumeJsonSource ResolveSource(
        IEnumerable<CandidateProjectSettings> projects,
        string? legalName) =>
        RequireCandidate(projects, legalName).ResumeSource;

    public static string ResolveCodexPrompt(
        IEnumerable<CandidateProjectSettings> projects,
        string? legalName)
    {
        var match = RequireCandidate(projects, legalName);
        if (string.IsNullOrWhiteSpace(match.CodexPrompt))
        {
            throw new InvalidOperationException(
                $"No Codex CLI prompt is configured for Legal Name '{legalName?.Trim()}'. " +
                "Enter the prompt for that candidate in Settings.");
        }

        return match.CodexPrompt;
    }

    private static CandidateProjectSettings RequireCandidate(
        IEnumerable<CandidateProjectSettings> projects,
        string? legalName)
    {
        var normalizedName = NormalizeLegalName(legalName);
        if (normalizedName.Length == 0)
        {
            throw new InvalidOperationException(
                "The tailoring request has no Legal Name. Save a Legal Name in Rorex and try again.");
        }

        return Find(projects, normalizedName)
            ?? throw new InvalidOperationException(
                $"No candidate is configured for Legal Name '{legalName?.Trim()}'. " +
                "Add that exact candidate in Settings.");
    }

    public static string? ResolveArtifactDirectory(
        IEnumerable<CandidateProjectSettings> projects,
        string? legalName)
    {
        var normalizedName = NormalizeLegalName(legalName);
        if (normalizedName.Length == 0)
        {
            return null;
        }

        var match = Find(projects, normalizedName);
        return string.IsNullOrWhiteSpace(match?.ArtifactDirectory)
            ? null
            : match.ArtifactDirectory;
    }

    public static ResumeAppearance ResolveAppearance(
        IEnumerable<CandidateProjectSettings>? projects,
        string? legalName)
    {
        var normalizedName = NormalizeLegalName(legalName);
        if (normalizedName.Length == 0 || projects is null)
        {
            return ResumeAppearance.Default.Normalize();
        }

        return (Find(projects, normalizedName)?.Appearance ?? ResumeAppearance.Default).Normalize();
    }

    private static CandidateProjectSettings? Find(
        IEnumerable<CandidateProjectSettings> projects,
        string normalizedName) =>
        projects.FirstOrDefault(project =>
            NormalizeLegalName(project.LegalName).Equals(
                normalizedName,
                StringComparison.Ordinal));

    public static string NormalizeLegalName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var source = value.Normalize(NormalizationForm.FormKC).Trim();
        var builder = new StringBuilder(source.Length);
        var pendingSpace = false;
        foreach (var character in source)
        {
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(char.ToUpperInvariant(character));
        }

        return builder.ToString();
    }
}

public sealed record GlobalProxySettings
{
    public bool Enabled { get; init; }
    public string Scheme { get; init; } = "http";
    public string Host { get; init; } = string.Empty;
    public int Port { get; init; } = 8080;
    public string BypassList { get; init; } = "localhost;127.0.0.1";
    public bool HasCredentials { get; init; }
}

public interface IInfrastructureAppSettingsStore
{
    Task<InfrastructureAppSettings?> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(InfrastructureAppSettings settings, CancellationToken cancellationToken = default);
}
