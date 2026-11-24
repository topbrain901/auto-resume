using RorexAutoResume.Core.Contracts;
using RorexAutoResume.Core.Models;
using RorexAutoResume.Core.Validation;

namespace RorexAutoResume.Tests;

public sealed class SubmitTailorJobRequestValidatorTests
{
    private readonly SubmitTailorJobRequestValidator _validator = new();

    [Fact]
    public void Validate_AcceptsExactLengthBoundariesAndToInputTrimsValues()
    {
        var urlPrefix = "https://example.test/";
        var request = new SubmitTailorJobRequest
        {
            LegalName = " Hunter Galarneau ",
            JobUrl = " " + urlPrefix + new string('u', SubmitTailorJobRequestValidator.JobUrlMaximumLength - urlPrefix.Length) + " ",
            Company = " " + new string('c', SubmitTailorJobRequestValidator.CompanyMaximumLength) + " ",
            Title = " " + new string('t', SubmitTailorJobRequestValidator.TitleMaximumLength) + " ",
            JobDescription = " " + new string('d', SubmitTailorJobRequestValidator.JobDescriptionMinimumLength) + " "
        };

        Assert.True(_validator.Validate(request).IsValid);
        var input = _validator.ToInput(request);
        Assert.Equal("Hunter Galarneau", input.LegalName);
        Assert.Equal(SubmitTailorJobRequestValidator.JobUrlMaximumLength, input.JobUrl.AbsoluteUri.Length);
        Assert.Equal(SubmitTailorJobRequestValidator.CompanyMaximumLength, input.Company.Length);
        Assert.Equal(SubmitTailorJobRequestValidator.TitleMaximumLength, input.Title.Length);
        Assert.Equal(SubmitTailorJobRequestValidator.JobDescriptionMinimumLength, input.JobDescription.Length);
    }

    [Fact]
    public void Validate_AcceptsMaximumDescriptionLength()
    {
        var request = ValidRequest() with
        {
            JobDescription = new string('d', SubmitTailorJobRequestValidator.JobDescriptionMaximumLength)
        };

        Assert.True(_validator.Validate(request).IsValid);
    }

    [Fact]
    public void Validate_PreservesTrimmedJobMetadata()
    {
        var request = ValidRequest() with
        {
            JobMetadata = new Dictionary<string, string>
            {
                [" workplace "] = " Remote ",
                ["skills"] = " C#, Azure "
            }
        };

        var result = _validator.Validate(request);
        var input = _validator.ToInput(request);

        Assert.True(result.IsValid);
        Assert.Equal("Remote", input.Metadata!["workplace"]);
        Assert.Equal("C#, Azure", input.Metadata["skills"]);
    }

    [Fact]
    public void Validate_RejectsOversizedJobMetadata()
    {
        var request = ValidRequest() with
        {
            JobMetadata = Enumerable.Range(0, SubmitTailorJobRequestValidator.JobMetadataMaximumFields + 1)
                .ToDictionary(index => $"field-{index}", _ => "value")
        };

        AssertError(_validator.Validate(request).Errors, "jobMetadata", "too_many_fields");
    }

    [Fact]
    public void Validate_NormalizesCanonicalClientInstanceIdAndRejectsInvalidValues()
    {
        var clientInstanceId = Guid.NewGuid().ToString("D");
        var valid = ValidRequest() with { ClientInstanceId = $" {clientInstanceId.ToUpperInvariant()} " };

        Assert.True(_validator.Validate(valid).IsValid);
        Assert.Equal(clientInstanceId, _validator.ToInput(valid).ClientInstanceId);

        var invalid = _validator.Validate(ValidRequest() with { ClientInstanceId = "chrome-profile-one" });
        var error = Assert.Single(invalid.Errors);
        Assert.Equal("clientInstanceId", error.Field);
        Assert.Equal("invalid_uuid", error.Code);
    }

    [Theory]
    [InlineData("", "jobUrl", "required")]
    [InlineData("ftp://example.test/job", "jobUrl", "invalid_url")]
    [InlineData("relative/job", "jobUrl", "invalid_url")]
    [InlineData("", "company", "required")]
    public void Validate_ReportsRequiredAndUrlErrors(string value, string expectedField, string expectedCode)
    {
        var request = expectedField == "company"
            ? ValidRequest() with { Company = value }
            : ValidRequest() with { JobUrl = value };

        var error = Assert.Single(_validator.Validate(request).Errors);

        Assert.Equal(expectedField, error.Field);
        Assert.Equal(expectedCode, error.Code);
    }

    [Fact]
    public void Validate_RejectsEveryValueOneCharacterOutsideLengthBounds()
    {
        var request = new SubmitTailorJobRequest
        {
            LegalName = "Hunter Galarneau",
            JobUrl = new string('u', SubmitTailorJobRequestValidator.JobUrlMaximumLength + 1),
            Company = new string('c', SubmitTailorJobRequestValidator.CompanyMaximumLength + 1),
            Title = new string('t', SubmitTailorJobRequestValidator.TitleMaximumLength + 1),
            JobDescription = new string('d', SubmitTailorJobRequestValidator.JobDescriptionMaximumLength + 1)
        };

        var errors = _validator.Validate(request).Errors;

        AssertError(errors, "jobUrl", "too_long");
        AssertError(errors, "company", "too_long");
        AssertError(errors, "title", "too_long");
        AssertError(errors, "jobDescription", "too_long");
    }

    [Fact]
    public void Validate_RejectsDescriptionOneCharacterBelowMinimum()
    {
        var result = _validator.Validate(ValidRequest() with
        {
            JobDescription = new string('d', SubmitTailorJobRequestValidator.JobDescriptionMinimumLength - 1)
        });

        var error = Assert.Single(result.Errors);
        Assert.Equal("jobDescription", error.Field);
        Assert.Equal("too_short", error.Code);
        Assert.Throws<ArgumentException>(() => _validator.ToInput(ValidRequest() with
        {
            JobDescription = new string('d', SubmitTailorJobRequestValidator.JobDescriptionMinimumLength - 1)
        }));
    }

    private static SubmitTailorJobRequest ValidRequest() => new()
    {
        LegalName = "Hunter Galarneau",
        JobUrl = "https://example.test/jobs/1",
        Company = "Example",
        Title = "Engineer",
        JobDescription = new string('d', SubmitTailorJobRequestValidator.JobDescriptionMinimumLength)
    };

    private static void AssertError(
        IEnumerable<ValidationError> errors,
        string field,
        string code) =>
        Assert.Contains(errors, error => error.Field == field && error.Code == code);
}

public sealed class ResumeDocumentValidatorTests
{
    private readonly ResumeDocumentValidator _validator = new();

    [Fact]
    public void Validate_AcceptsExactScalarAndCollectionBoundaries()
    {
        var resume = new ResumeDocument
        {
            Name = new string('n', 200),
            Contact = new string('c', 500),
            Title = new string('t', 300),
            HeadlineStack = new string('h', 500),
            Summary = Enumerable.Repeat("summary", 20).ToArray(),
            CoreSkills = Enumerable.Range(0, 50)
                .Select(index => new ResumeSkillGroup { Category = $"category {index}", Items = "skill" })
                .ToArray(),
            Experience = Enumerable.Range(0, 50)
                .Select(index => new ResumeExperience { Role = $"Engineer {index}" })
                .ToArray(),
            Education = Enumerable.Range(0, 20)
                .Select(index => new ResumeEducation { Degree = $"Degree {index}" })
                .ToArray()
        };

        Assert.True(_validator.Validate(resume).IsValid);
    }

    [Fact]
    public void Validate_ReportsEveryScalarAndCollectionOnePastMaximum()
    {
        var resume = new ResumeDocument
        {
            Name = new string('n', 201),
            Contact = new string('c', 501),
            Title = new string('t', 301),
            HeadlineStack = new string('h', 501),
            Summary = Enumerable.Repeat("summary", 21).ToArray(),
            CoreSkills = Enumerable.Repeat(new ResumeSkillGroup { Category = "category" }, 51).ToArray(),
            Experience = Enumerable.Repeat(new ResumeExperience { Role = "Engineer" }, 51).ToArray(),
            Education = Enumerable.Repeat(new ResumeEducation { Degree = "Degree" }, 21).ToArray()
        };

        var errors = _validator.Validate(resume).Errors;

        AssertError(errors, "name", "too_long");
        AssertError(errors, "contact", "too_long");
        AssertError(errors, "title", "too_long");
        AssertError(errors, "headline_stack", "too_long");
        AssertError(errors, "summary", "too_many_items");
        AssertError(errors, "core_skills", "too_many_items");
        AssertError(errors, "experience", "too_many_items");
        AssertError(errors, "education", "too_many_items");
    }

    [Theory]
    [InlineData("[Job Title - tailored]")]
    [InlineData("[ENTER YOUR NAME]")]
    [InlineData("Experienced engineer [placeholder value]")]
    public void Validate_RejectsKnownAndGenericPlaceholdersAnywhereInDocument(string placeholder)
    {
        var resume = ValidResume() with { Summary = [placeholder] };

        var result = _validator.Validate(resume);

        Assert.Contains(result.Errors, error => error.Field == "$" && error.Code == "placeholder");
    }

    [Fact]
    public void Validate_RejectsMissingPlaceholderNameAndExperienceWithoutRealRole()
    {
        var resume = ValidResume() with
        {
            Name = " [Your name]",
            Experience =
            [
                new ResumeExperience { Role = " [Role]", DisplayRole = "[Professional title]" },
                new ResumeExperience { Role = "", DisplayRole = "  " }
            ]
        };

        var errors = _validator.Validate(resume).Errors;

        AssertError(errors, "name", "placeholder");
        AssertError(errors, "$", "placeholder");
        AssertError(errors, "experience", "missing_role");
    }

    [Theory]
    [InlineData("[Tempus AI]")]
    [InlineData("[ ]")]
    [InlineData("[]")]
    [InlineData("[confidential employer]")]
    [InlineData("  [Upstart]  ")]
    public void Validate_RejectsCompanyEnclosedInBracketsWhateverTheContents(string company)
    {
        var resume = ValidResume() with
        {
            Experience = [new ResumeExperience { Role = "Engineer", Company = company }]
        };

        var errors = _validator.Validate(resume).Errors;

        AssertError(errors, "company", ResumeDocumentValidator.BracketedCompanyCode);
    }

    [Fact]
    public void Validate_RejectsBracketedCompanyLineAndHiringCompany()
    {
        var companyLine = ValidResume() with
        {
            Experience = [new ResumeExperience { Role = "Engineer", CompanyLine = "[Movable Ink] | Remote" }]
        };
        var hiringCompany = ValidResume() with
        {
            ExtractionContext = new ResumeExtractionContext { JdCompany = "[Stripe]" }
        };

        AssertError(
            _validator.Validate(companyLine).Errors,
            "company",
            ResumeDocumentValidator.BracketedCompanyCode);
        AssertError(
            _validator.Validate(hiringCompany).Errors,
            "company",
            ResumeDocumentValidator.BracketedCompanyCode);
    }

    [Theory]
    [InlineData("Tempus AI")]
    [InlineData("Tempus AI [Remote]")]
    [InlineData("")]
    public void Validate_AcceptsCompanyThatIsNotEnclosedInBrackets(string company)
    {
        var resume = ValidResume() with
        {
            Experience = [new ResumeExperience { Role = "Engineer", Company = company }]
        };

        Assert.True(_validator.Validate(resume).IsValid);
    }

    [Fact]
    public void Validate_AcceptsRealDisplayRoleWhenCanonicalRoleIsBlank()
    {
        var resume = ValidResume() with
        {
            Experience = [new ResumeExperience { DisplayRole = "Platform Engineer" }]
        };

        Assert.True(_validator.Validate(resume).IsValid);
    }

    private static ResumeDocument ValidResume() => new()
    {
        Name = "Ada Lovelace",
        Experience = [new ResumeExperience { Role = "Engineer" }]
    };

    private static void AssertError(
        IEnumerable<ValidationError> errors,
        string field,
        string code) =>
        Assert.Contains(errors, error => error.Field == field && error.Code == code);
}
