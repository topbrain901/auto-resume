using System.Text.Json;
using System.Text.Json.Nodes;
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
                var canonicalJson = CanonicalizeCommonAliases(candidate.Json);
                parsed = JsonSerializer.Deserialize<ResumeDocument>(canonicalJson, _options);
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
                    validation.Errors.Select(item => $"{item.Field} ({item.Code}): {item.Message}"));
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

    /// <summary>
    /// Converts the older/common resume shape emitted by some ChatGPT projects
    /// into the stable Rorex schema. Canonical fields always win when both are
    /// present, so this is backward compatibility rather than a second schema.
    /// </summary>
    private static string CanonicalizeCommonAliases(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject ??
                   throw new JsonException("The resume candidate must be a JSON object.");

        if (!Has(root, "contact"))
        {
            var contact = new[] { Text(root, "email"), Text(root, "phone"), Text(root, "location") }
                .Where(value => value.Length > 0);
            Set(root, "contact", string.Join(" | ", contact));
        }

        if (!Has(root, "headline_stack") && Has(root, "subtitle"))
        {
            Set(root, "headline_stack", Text(root, "subtitle"));
        }

        if (!Has(root, "core_skills"))
        {
            var legacySkills = Node(root, "technicalskills") as JsonObject ??
                               Node(root, "technical_skills") as JsonObject;
            if (legacySkills is not null)
            {
                var groups = new JsonArray();
                foreach (var (category, itemsNode) in legacySkills)
                {
                    var items = itemsNode switch
                    {
                        JsonArray array => string.Join(
                            ", ",
                            array.Select(item => NodeText(item)).Where(value => value.Length > 0)),
                        _ => NodeText(itemsNode)
                    };
                    groups.Add(new JsonObject
                    {
                        ["category"] = category,
                        ["items"] = items
                    });
                }

                root["core_skills"] = groups;
            }
        }

        var experience = Node(root, "experience") as JsonArray;
        if (experience is not null)
        {
            foreach (var entry in experience.OfType<JsonObject>())
            {
                var legacyTitle = Text(entry, "title");
                if (!Has(entry, "role") && legacyTitle.Length > 0)
                {
                    Set(entry, "role", legacyTitle);
                }

                if (!Has(entry, "display_role") && legacyTitle.Length > 0)
                {
                    Set(entry, "display_role", legacyTitle);
                }
            }
        }

        if (!Has(root, "title"))
        {
            var title = Text(root, "subtitle");
            if (title.Length == 0 && experience is not null)
            {
                var first = experience.OfType<JsonObject>().FirstOrDefault();
                title = first is null
                    ? string.Empty
                    : FirstNotBlank(Text(first, "display_role"), Text(first, "role"), Text(first, "title"));
            }

            Set(root, "title", title);
        }

        return root.ToJsonString();
    }

    private static JsonNode? Node(JsonObject value, string name) =>
        value.FirstOrDefault(property =>
            string.Equals(property.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    private static bool Has(JsonObject value, string name) =>
        value.Any(property =>
            string.Equals(property.Key, name, StringComparison.OrdinalIgnoreCase));

    private static string Text(JsonObject value, string name) => NodeText(Node(value, name));

    private static string NodeText(JsonNode? value)
    {
        if (value is null)
        {
            return string.Empty;
        }

        try
        {
            return value.GetValue<string>().Trim();
        }
        catch (InvalidOperationException)
        {
            return string.Empty;
        }
    }

    private static void Set(JsonObject value, string name, string text)
    {
        if (!Has(value, name))
        {
            value[name] = text;
        }
    }

    private static string FirstNotBlank(params string[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

    private static string DescribeFailure(
        int index,
        JsonObjectCandidate candidate,
        string message) =>
        $"Candidate {index + 1} ({(candidate.IsFenced ? "fenced" : "plain")}, " +
        $"offset {candidate.StartIndex}) failed: {message}";
}
