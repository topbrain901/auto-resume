using RorexAutoResume.Infrastructure.Persistence;

namespace RorexAutoResume.Tests;

public sealed class CandidateProjectRoutingTests
{
    private static readonly CandidateProjectSettings[] Projects =
    [
        new()
        {
            LegalName = "Brandon Rossler",
            ChatGptProjectUrl = "https://chatgpt.com/g/brandon/project",
            ArtifactDirectory = @"C:\Resumes\Brandon"
        },
        new()
        {
            LegalName = "Hunter Galarneau",
            ChatGptProjectUrl = "https://chatgpt.com/g/hunter/project",
            ArtifactDirectory = @"C:\Resumes\Hunter"
        }
    ];

    [Fact]
    public void Resolve_MatchesLegalNameWithoutCaseOrWhitespaceSensitivity()
    {
        var result = CandidateProjectRouting.Resolve(
            Projects,
            "  hunter\u00A0galarneau ");

        Assert.Equal("https://chatgpt.com/g/hunter/project", result);
        Assert.Equal(
            @"C:\Resumes\Hunter",
            CandidateProjectRouting.ResolveArtifactDirectory(
                Projects,
                "HUNTER GALARNEAU"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Unknown Candidate")]
    public void Resolve_RejectsMissingOrUnconfiguredLegalName(string legalName)
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => CandidateProjectRouting.Resolve(Projects, legalName));

        Assert.Contains("Legal Name", error.Message);
    }
}
