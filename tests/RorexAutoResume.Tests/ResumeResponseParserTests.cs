using RorexAutoResume.Core.Json;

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
    public void TryParse_ReportsCandidateFailuresWhenNoResumeIsValid()
    {
        const string response = """Before {not-json} after {"title":"Missing name"}""";

        var success = _parser.TryParse(response, out var document, out var error);

        Assert.False(success);
        Assert.Null(document);
        Assert.Contains("2 balanced JSON object candidate(s)", error);
        Assert.Contains("name", error);
    }
}
