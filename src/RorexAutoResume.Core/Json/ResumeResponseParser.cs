using System.Text.Json;
using RorexAutoResume.Core.Models;
using RorexAutoResume.Core.Validation;

namespace RorexAutoResume.Core.Json;

/// <summary>
/// Selects the highest-preference JSON object that can be deserialized,
/// normalized, and validated as a resume document.
/// </summary>
public sealed class ResumeResponseParser
{
    private static readonly JsonSerializerOptions DefaultOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly JsonSerializerOptions _options;
    private readonly ResumeDocumentValidator _validator;

    public ResumeResponseParser(
        JsonSerializerOptions? options = null,
        ResumeDocumentValidator? validator = null)
    {
        _options = options ?? DefaultOptions;
        _validator = validator ?? new ResumeDocumentValidator();
    }

    public ResumeDocument Parse(string response)
    {
        if (TryParse(response, out var document, out var error))
        {
            return document!;
        }

        throw new FormatException(error);
    }

    public bool TryParse(
        string? response,
        out ResumeDocument? document,
        out string? error)
    {
        document = null;
        error = null;
        var candidates = JsonObjectExtractor.EnumerateCandidates(response);
        if (candidates.Count == 0)
        {
            error = "The response does not contain a balanced JSON object.";
            return false;
        }

        var failures = new List<string>(candidates.Count);
        for (var index = 0; index < candidates.Count; index++)
        {
            var candidate = candidates[index];
            ResumeDocument? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<ResumeDocument>(candidate.Json, _options);
            }
            catch (JsonException exception)
            {
                failures.Add(DescribeFailure(index, candidate, exception.Message));
                continue;
            }
            catch (NotSupportedException exception)
            {
                failures.Add(DescribeFailure(index, candidate, exception.Message));
                continue;
            }

            if (parsed is null)
            {
                failures.Add(DescribeFailure(index, candidate, "The JSON object deserialized to null."));
                continue;
            }

            var normalized = parsed.Normalize();
            var validation = _validator.Validate(normalized);
            if (!validation.IsValid)
            {
                var validationMessage = string.Join(
                    " ",
                    validation.Errors.Select(item => $"{item.Field}: {item.Message}"));
                failures.Add(DescribeFailure(index, candidate, validationMessage));
                continue;
            }

            document = normalized;
            return true;
        }

        error =
            $"None of the {candidates.Count} balanced JSON object candidate(s) matched the resume schema. " +
            string.Join(" ", failures);
        return false;
    }

    private static string DescribeFailure(
        int index,
        JsonObjectCandidate candidate,
        string message) =>
        $"Candidate {index + 1} ({(candidate.IsFenced ? "fenced" : "plain")}, " +
        $"offset {candidate.StartIndex}) failed: {message}";
}
