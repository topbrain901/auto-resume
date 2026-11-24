using System.Text.Json;
using System.Text.RegularExpressions;
using RorexAutoResume.Core.Configuration;
using RorexAutoResume.Core.Contracts;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Core.Models;

namespace RorexAutoResume.Core.Validation;

public sealed record ValidationError(string Field, string Code, string Message);

public sealed class ValidationResult
{
    private ValidationResult(IReadOnlyList<ValidationError> errors)
    {
        Errors = errors;
    }

    public IReadOnlyList<ValidationError> Errors { get; }
    public bool IsValid => Errors.Count == 0;

    public static ValidationResult Valid { get; } = new([]);

    public static ValidationResult FromErrors(IEnumerable<ValidationError> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        return new ValidationResult(errors.ToArray());
    }

    public static ValidationResult Combine(params ValidationResult[] results) =>
        FromErrors(results.SelectMany(result => result.Errors));
}

public interface IValidator<in T>
{
    ValidationResult Validate(T value);
}

public sealed class SubmitTailorJobRequestValidator : IValidator<SubmitTailorJobRequest>
{
    public const int ClientInstanceIdMaximumLength = 36;
    public const int LegalNameMaximumLength = 160;
    public const int JobUrlMaximumLength = 2048;
    public const int CompanyMaximumLength = 80;
    public const int TitleMaximumLength = 160;
    public const int JobDescriptionMinimumLength = 200;
    public const int JobDescriptionMaximumLength = 200_000;
    public const int JobMetadataMaximumFields = 40;
    public const int JobMetadataKeyMaximumLength = 80;
    public const int JobMetadataValueMaximumLength = 2_000;

    public ValidationResult Validate(SubmitTailorJobRequest value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var errors = new List<ValidationError>();
        var legalName = value.LegalName?.Trim() ?? string.Empty;
        var jobUrl = value.JobUrl?.Trim() ?? string.Empty;
        var company = value.Company?.Trim() ?? string.Empty;
        var title = value.Title?.Trim() ?? string.Empty;
        var description = value.JobDescription?.Trim() ?? string.Empty;
        var clientInstanceId = value.ClientInstanceId?.Trim() ?? string.Empty;

        if (clientInstanceId.Length > 0 &&
            (clientInstanceId.Length > ClientInstanceIdMaximumLength ||
             !Guid.TryParseExact(clientInstanceId, "D", out _)))
        {
            errors.Add(new(
                "clientInstanceId",
                "invalid_uuid",
                "The client instance ID must be a canonical UUID."));
        }

        ValidateRequiredLength(
            errors,
            "legalName",
            legalName,
            LegalNameMaximumLength,
            "Legal Name");

        if (jobUrl.Length == 0)
        {
            errors.Add(new("jobUrl", "required", "A job URL is required."));
        }
        else if (jobUrl.Length > JobUrlMaximumLength)
        {
            errors.Add(new("jobUrl", "too_long", $"The job URL must be {JobUrlMaximumLength} characters or fewer."));
        }
        else if (!Uri.TryCreate(jobUrl, UriKind.Absolute, out var uri) ||
                 (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            errors.Add(new("jobUrl", "invalid_url", "A valid HTTP(S) job URL is required."));
        }

        ValidateRequiredLength(errors, "company", company, CompanyMaximumLength, "Company");
        ValidateRequiredLength(errors, "title", title, TitleMaximumLength, "Job title");

        if (description.Length < JobDescriptionMinimumLength)
        {
            errors.Add(new(
                "jobDescription",
                "too_short",
                $"The job description must be at least {JobDescriptionMinimumLength} characters."));
        }
        else if (description.Length > JobDescriptionMaximumLength)
        {
            errors.Add(new(
                "jobDescription",
                "too_long",
                $"The job description must be {JobDescriptionMaximumLength} characters or fewer."));
        }

        var metadata = value.JobMetadata ?? new Dictionary<string, string>();
        if (metadata.Count > JobMetadataMaximumFields)
        {
            errors.Add(new(
                "jobMetadata",
                "too_many_fields",
                $"Job metadata cannot contain more than {JobMetadataMaximumFields} fields."));
        }
        foreach (var (key, metadataValue) in metadata)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Trim().Length > JobMetadataKeyMaximumLength)
            {
                errors.Add(new("jobMetadata", "invalid_key", $"Job metadata keys must be 1-{JobMetadataKeyMaximumLength} characters."));
                break;
            }
            if ((metadataValue?.Trim().Length ?? 0) > JobMetadataValueMaximumLength)
            {
                errors.Add(new("jobMetadata", "value_too_long", $"Job metadata values must be {JobMetadataValueMaximumLength} characters or fewer."));
                break;
            }
        }

        return ValidationResult.FromErrors(errors);
    }

    public TailorJobInput ToInput(SubmitTailorJobRequest value)
    {
        var result = Validate(value);
        if (!result.IsValid)
        {
            throw new ArgumentException(
                string.Join(" ", result.Errors.Select(error => error.Message)),
                nameof(value));
        }

        return new TailorJobInput(
            new Uri(value.JobUrl.Trim(), UriKind.Absolute),
            value.Company.Trim(),
            value.Title.Trim(),
            value.JobDescription.Trim(),
            string.IsNullOrWhiteSpace(value.ClientInstanceId)
                ? string.Empty
                : Guid.ParseExact(value.ClientInstanceId.Trim(), "D").ToString("D"),
            value.LegalName.Trim(),
            (value.JobMetadata ?? new Dictionary<string, string>())
                .Where(pair => !string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
                .GroupBy(pair => pair.Key.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => group.Last().Value.Trim(),
                    StringComparer.OrdinalIgnoreCase));
    }

    private static void ValidateRequiredLength(
        ICollection<ValidationError> errors,
        string field,
        string value,
        int maximumLength,
        string displayName)
    {
        if (value.Length == 0)
        {
            errors.Add(new(field, "required", $"{displayName} is required."));
        }
        else if (value.Length > maximumLength)
        {
            errors.Add(new(field, "too_long", $"{displayName} must be {maximumLength} characters or fewer."));
        }
    }
}

public sealed partial class ResumeDocumentValidator : IValidator<ResumeDocument>
{
    public const string BracketedCompanyCode = "bracketed_company";

    private static readonly string[] PlaceholderFragments =
    [
        "[Job Title",
        "[Professional title",
        "[Brief 2-3",
        "[Achievement bullet",
        "[Sub Skills",
        "[Core Skills used]",
        "[One short sentence"
    ];

    public ValidationResult Validate(ResumeDocument value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var errors = new List<ValidationError>();
        var name = value.Name?.Trim() ?? string.Empty;

        if (name.Length == 0)
        {
            errors.Add(new("name", "required", "The resume name is required."));
        }
        else if (name.StartsWith('['))
        {
            errors.Add(new("name", "placeholder", "The resume name cannot be a template placeholder."));
        }

        if (ContainsKnownPlaceholder(value))
        {
            errors.Add(new("$", "placeholder", "The resume contains unresolved template placeholders."));
        }

        if (HasBracketedCompany(value))
        {
            errors.Add(new(
                "company",
                BracketedCompanyCode,
                "A company name is enclosed in brackets. The resume must be requested again."));
        }

        var experience = value.Experience ?? [];
        if (experience.Count > 0 && !experience.Any(entry =>
                !string.IsNullOrWhiteSpace(entry?.Role) && !entry.Role.TrimStart().StartsWith('[') ||
                !string.IsNullOrWhiteSpace(entry?.DisplayRole) && !entry.DisplayRole.TrimStart().StartsWith('[')))
        {
            errors.Add(new(
                "experience",
                "missing_role",
                "At least one experience entry must contain a real role when experience is present."));
        }

        AddLengthError(errors, "name", value.Name, 200);
        AddLengthError(errors, "contact", value.Contact, 500);
        AddLengthError(errors, "title", value.Title, 300);
        AddLengthError(errors, "headline_stack", value.HeadlineStack, 500);

        if ((value.Summary?.Count ?? 0) > 20)
        {
            errors.Add(new("summary", "too_many_items", "Summary cannot contain more than 20 entries."));
        }

        if ((value.CoreSkills?.Count ?? 0) > 50)
        {
            errors.Add(new("core_skills", "too_many_items", "Core skills cannot contain more than 50 entries."));
        }

        if (experience.Count > 50)
        {
            errors.Add(new("experience", "too_many_items", "Experience cannot contain more than 50 entries."));
        }

        if ((value.Education?.Count ?? 0) > 20)
        {
            errors.Add(new("education", "too_many_items", "Education cannot contain more than 20 entries."));
        }

        return ValidationResult.FromErrors(errors);
    }

    /// <summary>
    /// True when a parser or validation message reports a company wrapped in
    /// square brackets. The text inside the brackets does not matter.
    /// </summary>
    public static bool IndicatesBracketedCompany(string? parserError) =>
        parserError?.Contains(BracketedCompanyCode, StringComparison.Ordinal) == true;

    /// <summary>
    /// True when the whole company value is wrapped in square brackets, such
    /// as "[Tempus AI]", "[ ]", or "[]". A company line whose company segment
    /// is wrapped, such as "[Tempus AI] | Remote", is included.
    /// </summary>
    public static bool IsBracketEnclosed(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var text = value.Trim();
        if (text.Length >= 2 && text[0] == '[' && text[^1] == ']')
        {
            return true;
        }

        var separator = text.IndexOf('|');
        return separator > 0 && IsWholeValueBracketed(text[..separator]);
    }

    private static bool IsWholeValueBracketed(string value)
    {
        var text = value.Trim();
        return text.Length >= 2 && text[0] == '[' && text[^1] == ']';
    }

    private static bool HasBracketedCompany(ResumeDocument value)
    {
        if (IsBracketEnclosed(value.ExtractionContext?.JdCompany))
        {
            return true;
        }

        return (value.Experience ?? []).Any(entry =>
            entry is not null && IsBracketEnclosed(PrintedCompany(entry)));
    }

    private static string PrintedCompany(ResumeExperience entry)
    {
        var company = entry.Company?.Trim() ?? string.Empty;
        return company.Length > 0
            ? company
            : entry.CompanyLine?.Trim() ?? string.Empty;
    }

    private static bool ContainsKnownPlaceholder(ResumeDocument value)
    {
        var json = JsonSerializer.Serialize(value);
        return PlaceholderFragments.Any(fragment =>
            json.Contains(fragment, StringComparison.OrdinalIgnoreCase)) ||
            GenericPlaceholderRegex().IsMatch(json);
    }

    private static void AddLengthError(
        ICollection<ValidationError> errors,
        string field,
        string? value,
        int maximumLength)
    {
        if (value?.Length > maximumLength)
        {
            errors.Add(new(field, "too_long", $"{field} must be {maximumLength} characters or fewer."));
        }
    }

    [GeneratedRegex(@"\[(?:insert|enter|your|placeholder)\b[^\]]*\]", RegexOptions.IgnoreCase)]
    private static partial Regex GenericPlaceholderRegex();
}

public sealed class AutoResumeSettingsValidator : IValidator<AutoResumeSettings>
{
    public ValidationResult Validate(AutoResumeSettings value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var errors = new List<ValidationError>();

        Require(errors, nameof(value.DataDirectory), value.DataDirectory);
        Require(errors, nameof(value.ArtifactDirectory), value.ArtifactDirectory);
        Require(errors, nameof(value.WorkerExecutablePath), value.WorkerExecutablePath);

        if (value.MaxConcurrentJobs is < 1 or > 10)
        {
            errors.Add(new(nameof(value.MaxConcurrentJobs), "out_of_range", "MaxConcurrentJobs must be between 1 and 10."));
        }

        if (value.MaxAttempts is < 1 or > 100)
        {
            errors.Add(new(nameof(value.MaxAttempts), "out_of_range", "MaxAttempts must be between 1 and 100."));
        }

        Positive(errors, nameof(value.WorkerTimeout), value.WorkerTimeout);
        Positive(errors, nameof(value.PollInterval), value.PollInterval);
        Positive(errors, nameof(value.RetryBaseDelay), value.RetryBaseDelay);
        Positive(errors, nameof(value.RetryMaximumDelay), value.RetryMaximumDelay);

        if (value.RetryMaximumDelay < value.RetryBaseDelay)
        {
            errors.Add(new(
                nameof(value.RetryMaximumDelay),
                "out_of_range",
                "RetryMaximumDelay cannot be less than RetryBaseDelay."));
        }

        if (value.MaximumArtifactBytes <= 0)
        {
            errors.Add(new(nameof(value.MaximumArtifactBytes), "out_of_range", "MaximumArtifactBytes must be positive."));
        }

        return ValidationResult.FromErrors(errors);
    }

    private static void Require(ICollection<ValidationError> errors, string field, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add(new(field, "required", $"{field} is required."));
        }
    }

    private static void Positive(ICollection<ValidationError> errors, string field, TimeSpan value)
    {
        if (value <= TimeSpan.Zero)
        {
            errors.Add(new(field, "out_of_range", $"{field} must be positive."));
        }
    }
}
