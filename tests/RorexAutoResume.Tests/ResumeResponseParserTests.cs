using RorexAutoResume.Core.Json;
using RorexAutoResume.Core.Validation;

namespace RorexAutoResume.Tests;

public sealed class ResumeResponseParserTests
{
    private readonly ResumeResponseParser _parser = new();

    [Fact]
    public void TryParse_SelectsNewestValidCandidateAndSkipsNewerInvalidCandidate()
    {
        const string response =
            """
            {"name":"Older Valid","summary":["  Reliable systems  "]}
            {"name":"[Your name]","summary":["invalid placeholder"]}
            """;

        var success = _parser.TryParse(response, out var document, out var error);

        Assert.True(success, error);
        Assert.NotNull(document);
        Assert.Equal("Older Valid", document.Name);
        Assert.Equal(["Reliable systems"], document.Summary);
    }

    [Fact]
    public void TryParse_PrefersValidFencedCandidateOverNewerPlainCandidate()
    {
        const string response =
            """
            ```json
            {"name":"Fenced Resume"}
            ```
            {"name":"Newer Plain Resume"}
            """;

        var document = _parser.Parse(response);

        Assert.Equal("Fenced Resume", document.Name);
    }

    [Fact]
    public void TryParse_SelectsNewestValidFencedCandidate()
    {
        const string response =
            """
            ```json
            {"name":"Old Fenced Resume"}
            {"name":"New Fenced Resume"}
            ```
            """;

        var document = _parser.Parse(response);

        Assert.Equal("New Fenced Resume", document.Name);
    }

    [Fact]
    public void TryParse_NormalizesNullCollectionsAndEntries()
    {
        const string response =
            """
            {
              "name":"  Ada Lovelace  ",
              "summary":null,
              "core_skills":[null,{"category":"  Languages  ","items":" C# "}],
              "experience":[null,{"role":" Engineer ","bullets":null}],
              "education":null
            }
            """;

        var document = _parser.Parse(response);

        Assert.Equal("Ada Lovelace", document.Name);
        Assert.Empty(document.Summary);
        Assert.Equal("Languages", Assert.Single(document.CoreSkills).Category);
        Assert.Equal("Engineer", Assert.Single(document.Experience).Role);
        Assert.Empty(document.Education);
    }

    [Fact]
    public void TryParse_PreservesNormalizedJobMetadataForArtifactNaming()
    {
        const string response =
            """
            {
              "name": "Brandon Rossler",
              "extraction_context": {
                "jd_company": "  Wells Fargo  ",
                "jd_role": "  Principal Engineer - Java Full Stack  "
              }
            }
            """;

        var document = _parser.Parse(response);

        Assert.NotNull(document.ExtractionContext);
        Assert.Equal("Wells Fargo", document.ExtractionContext.JdCompany);
        Assert.Equal(
            "Principal Engineer - Java Full Stack",
            document.ExtractionContext.JdRole);
    }

    [Fact]
    public void TryParse_AcceptsProjectResponseWithStringSummaryAndAdditionalResearchMetadata()
    {
        const string response =
            """
            {
              "name": "Brandon Matthew Rossler",
              "contact": "brandon@example.com",
              "summary": "Senior geospatial software engineer.",
              "core_skills": [
                {
                  "category": "Geospatial Libraries",
                  "items": "Rasterio, GeoPandas, NumPy, GDAL"
                }
              ],
              "experience": [
                {
                  "company": "Ursa Space Systems",
                  "role": "Senior Geospatial Software Engineer",
                  "bullets": ["Built production geospatial pipelines."]
                }
              ],
              "certifications": [],
              "education": [],
              "extraction_context": {
                "selected_companies": [
                  {
                    "company": "Ursa Space Systems",
                    "hq": "Ithaca, NY",
                    "role": "Senior Geospatial Software Engineer"
                  }
                ],
                "jd_company": "M33",
                "jd_role": "Senior Geospatial Software Engineer"
              }
            }
            """;

        var document = _parser.Parse(response);

        Assert.Equal("Brandon Matthew Rossler", document.Name);
        Assert.Equal(["Senior geospatial software engineer."], document.Summary);
        Assert.Equal("Rasterio, GeoPandas, NumPy, GDAL", Assert.Single(document.CoreSkills).Items);
        Assert.Equal("M33", document.ExtractionContext?.JdCompany);
    }

    [Fact]
    public void TryParse_NormalizesLegacyChatGptResumeAliases()
    {
        const string response =
            """
            {
              "name": "Hunter Galarneau",
              "email": "hunter@example.com",
              "phone": "+1 (850) 359-9907",
              "location": "Zephyrhills, FL 33541",
              "summary": "Software engineer with over 10 years of experience.",
              "subtitle": "",
              "technicalskills": {
                "Languages": "TypeScript, JavaScript, Python",
                "Cloud & Messaging": "AWS Lambda, Amazon SQS"
              },
              "experience": [
                {
                  "company": "UJET",
                  "location": "San Francisco, CA (Remote)",
                  "title": "Lead Software Engineer, CRM Integrations",
                  "dates": "02/2023 - 09/2026",
                  "bullets": ["Led CRM integration delivery."],
                  "impact": ""
                }
              ],
              "education": [
                {
                  "degree": "Bachelor of Science in Computer Science",
                  "school": "University of Florida",
                  "location": "Gainesville, FL",
                  "dates": "2011 - 2015"
                }
              ]
            }
            """;

        var document = _parser.Parse(response);

        Assert.Equal(
            "hunter@example.com | +1 (850) 359-9907 | Zephyrhills, FL 33541",
            document.Contact);
        Assert.Equal("Lead Software Engineer, CRM Integrations", document.Title);
        Assert.Equal("Lead Software Engineer, CRM Integrations", Assert.Single(document.Experience).Role);
        Assert.Equal("Lead Software Engineer, CRM Integrations", Assert.Single(document.Experience).DisplayRole);
        Assert.Collection(
            document.CoreSkills,
            skill =>
            {
                Assert.Equal("Languages", skill.Category);
                Assert.Equal("TypeScript, JavaScript, Python", skill.Items);
            },
            skill =>
            {
                Assert.Equal("Cloud & Messaging", skill.Category);
                Assert.Equal("AWS Lambda, Amazon SQS", skill.Items);
            });
    }

    [Fact]
    public void TryParse_CanonicalFieldsWinOverLegacyAliases()
    {
        const string response =
            """
            {
              "name": "Ada",
              "contact": "canonical@example.com",
              "email": "legacy@example.com",
              "title": "Canonical Title",
              "core_skills": [{"category":"Canonical","items":"C#"}],
              "technicalskills": {"Legacy":"Java"},
              "experience": [
                {
                  "company": "Acme",
                  "role": "Canonical Role",
                  "display_role": "Canonical Display Role",
                  "title": "Legacy Role"
                }
              ]
            }
            """;

        var document = _parser.Parse(response);

        Assert.Equal("canonical@example.com", document.Contact);
        Assert.Equal("Canonical Title", document.Title);
        Assert.Equal("Canonical", Assert.Single(document.CoreSkills).Category);
        Assert.Equal("Canonical Role", Assert.Single(document.Experience).Role);
        Assert.Equal("Canonical Display Role", Assert.Single(document.Experience).DisplayRole);
    }

    [Fact]
    public void TryParse_ReportsCandidateFailuresWhenNoResumeIsValid()
    {
        const string response = """Before {not-json} after {"title":"Missing name"}""";

        var success = _parser.TryParse(response, out var document, out var error);

        Assert.False(success);
        Assert.Null(document);
        Assert.Contains("2 balanced JSON object candidate(s)", error);
        Assert.Contains("name", error);
    }

    [Theory]
    [InlineData("[Tempus AI]")]
    [InlineData("[ ]")]
    [InlineData("[]")]
    [InlineData("[any employer at all]")]
    public void TryParse_RejectsCompanyEnclosedInBrackets(string company)
    {
        var response =
            $$"""
            {"name":"Andrew Smith","experience":[{"role":"Engineer","company":"{{company}}"}]}
            """;

        var success = _parser.TryParse(response, out var document, out var error);

        Assert.False(success);
        Assert.Null(document);
        Assert.True(ResumeDocumentValidator.IndicatesBracketedCompany(error));
    }
}
