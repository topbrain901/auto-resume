using System.Text.Json;
using System.Text.Json.Serialization;

namespace RorexAutoResume.Core.Models;

/// <summary>
/// Typed representation of the stable Rorex resume JSON contract.
/// JsonPropertyName attributes intentionally preserve its snake_case keys.
/// </summary>
public sealed record ResumeDocument
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("contact")]
    public string Contact { get; init; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; init; } = string.Empty;

    [JsonPropertyName("headline_stack")]
    public string HeadlineStack { get; init; } = string.Empty;

    [JsonPropertyName("summary")]
    [JsonConverter(typeof(StringOrStringArrayConverter))]
    public IReadOnlyList<string> Summary { get; init; } = [];

    [JsonPropertyName("core_skills")]
    public IReadOnlyList<ResumeSkillGroup> CoreSkills { get; init; } = [];

    [JsonPropertyName("experience")]
    public IReadOnlyList<ResumeExperience> Experience { get; init; } = [];

    [JsonPropertyName("education")]
    public IReadOnlyList<ResumeEducation> Education { get; init; } = [];

    [JsonPropertyName("extraction_context")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResumeExtractionContext? ExtractionContext { get; init; }

    public ResumeDocument Normalize()
    {
        static string Clean(string? value) => value?.Trim() ?? string.Empty;

        return this with
        {
            Name = Clean(Name),
            Contact = Clean(Contact),
            Title = Clean(Title),
            HeadlineStack = Clean(HeadlineStack),
            Summary = (Summary ?? []).Select(Clean).Where(value => value.Length > 0).ToArray(),
            CoreSkills = (CoreSkills ?? [])
                .Where(skill => skill is not null)
                .Select(skill => skill.Normalize())
                .Where(skill => skill.Category.Length > 0 || skill.Items.Length > 0)
                .ToArray(),
            Experience = (Experience ?? [])
                .Where(entry => entry is not null)
                .Select(entry => entry.Normalize())
                .Where(entry =>
                    entry.Role.Length > 0 ||
                    entry.DisplayRole.Length > 0 ||
                    entry.Company.Length > 0 ||
                    entry.Bullets.Count > 0)
                .ToArray(),
            Education = (Education ?? [])
                .Where(entry => entry is not null)
                .Select(entry => entry.Normalize())
                .Where(entry =>
                    entry.Degree.Length > 0 ||
                    entry.School.Length > 0 ||
                    entry.Location.Length > 0 ||
                    entry.Dates.Length > 0)
                .ToArray(),
            ExtractionContext = ExtractionContext?.Normalize()
        };
    }
}

public sealed record ResumeExtractionContext
{
    [JsonPropertyName("jd_company")]
    public string JdCompany { get; init; } = string.Empty;

    [JsonPropertyName("jd_role")]
    public string JdRole { get; init; } = string.Empty;

    public ResumeExtractionContext Normalize() => this with
    {
        JdCompany = JdCompany?.Trim() ?? string.Empty,
        JdRole = JdRole?.Trim() ?? string.Empty
    };
}

public sealed class StringOrStringArrayConverter : JsonConverter<IReadOnlyList<string>>
{
    public override IReadOnlyList<string> Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var value = reader.GetString();
            return string.IsNullOrWhiteSpace(value) ? [] : [value];
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("Expected a string or an array of strings.");
        }

        var values = new List<string>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.String)
            {
                throw new JsonException("Summary arrays may contain only strings.");
            }

            values.Add(reader.GetString() ?? string.Empty);
        }

        if (reader.TokenType != JsonTokenType.EndArray)
        {
            throw new JsonException("The summary array was not terminated.");
        }

        return values;
    }

    public override void Write(
        Utf8JsonWriter writer,
        IReadOnlyList<string> value,
        JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var item in value)
        {
            writer.WriteStringValue(item);
        }

        writer.WriteEndArray();
    }
}

public sealed record ResumeSkillGroup
{
    [JsonPropertyName("category")]
    public string Category { get; init; } = string.Empty;

    [JsonPropertyName("items")]
    public string Items { get; init; } = string.Empty;

    public ResumeSkillGroup Normalize() => this with
    {
        Category = Category?.Trim() ?? string.Empty,
        Items = Items?.Trim() ?? string.Empty
    };
}

public sealed record ResumeExperience
{
    [JsonPropertyName("role")]
    public string Role { get; init; } = string.Empty;

    [JsonPropertyName("display_role")]
    public string DisplayRole { get; init; } = string.Empty;

    [JsonPropertyName("company")]
    public string Company { get; init; } = string.Empty;

    [JsonPropertyName("location")]
    public string Location { get; init; } = string.Empty;

    [JsonPropertyName("dates")]
    public string Dates { get; init; } = string.Empty;

    [JsonPropertyName("company_line")]
    public string CompanyLine { get; init; } = string.Empty;

    [JsonPropertyName("role_description")]
    public string RoleDescription { get; init; } = string.Empty;

    [JsonPropertyName("technologies")]
    public string Technologies { get; init; } = string.Empty;

    [JsonPropertyName("bullets")]
    public IReadOnlyList<string> Bullets { get; init; } = [];

    public ResumeExperience Normalize()
    {
        static string Clean(string? value) => value?.Trim() ?? string.Empty;
        var role = Clean(Role);
        var displayRole = Clean(DisplayRole);

        return this with
        {
            Role = role,
            DisplayRole = displayRole.Length == 0 ? role : displayRole,
            Company = Clean(Company),
            Location = Clean(Location),
            Dates = Clean(Dates),
            CompanyLine = Clean(CompanyLine),
            RoleDescription = Clean(RoleDescription),
            Technologies = Clean(Technologies),
            Bullets = (Bullets ?? []).Select(Clean).Where(value => value.Length > 0).ToArray()
        };
    }
}

public sealed record ResumeEducation
{
    [JsonPropertyName("degree")]
    public string Degree { get; init; } = string.Empty;

    [JsonPropertyName("school")]
    public string School { get; init; } = string.Empty;

    [JsonPropertyName("location")]
    public string Location { get; init; } = string.Empty;

    [JsonPropertyName("dates")]
    public string Dates { get; init; } = string.Empty;

    public ResumeEducation Normalize() => this with
    {
        Degree = Degree?.Trim() ?? string.Empty,
        School = School?.Trim() ?? string.Empty,
        Location = Location?.Trim() ?? string.Empty,
        Dates = Dates?.Trim() ?? string.Empty
    };
}
