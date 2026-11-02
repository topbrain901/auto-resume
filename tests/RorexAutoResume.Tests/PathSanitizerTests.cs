using RorexAutoResume.Core.IO;

namespace RorexAutoResume.Tests;

public sealed class PathSanitizerTests
{
    [Theory]
    [InlineData(@"  Acme   Corp: Platform/Lead?.pdf  ", "Acme Corp- Platform-Lead-.pdf")]
    [InlineData("...", "resume")]
    [InlineData("", "resume")]
    [InlineData("alpha\u0001beta", "alpha-beta")]
    [InlineData("ＡＣＭＥ.txt", "ACME.txt")]
    public void SanitizeFileName_NormalizesUnsafeInput(string value, string expected)
    {
        Assert.Equal(expected, PathSanitizer.SanitizeFileName(value));
    }

    [Theory]
    [InlineData("CON", "_CON")]
    [InlineData("con.pdf", "_con.pdf")]
    [InlineData("LPT9.txt", "_LPT9.txt")]
    [InlineData("NUL", "_NUL")]
    public void SanitizeFileName_DisarmsReservedWindowsDeviceNames(string value, string expected)
    {
        Assert.Equal(expected, PathSanitizer.SanitizeFileName(value));
    }

    [Fact]
    public void SanitizeFileName_TruncatesStemWhilePreservingExtension()
    {
        var result = PathSanitizer.SanitizeFileName("very-long-resume-name.pdf", maximumLength: 12);

        Assert.Equal("very-lon.pdf", result);
        Assert.Equal(12, result.Length);
    }

    [Fact]
    public void SanitizeFileName_CanonicalizesCollidingUnsafeSeparatorsDeterministically()
    {
        var forwardSlash = PathSanitizer.SanitizeFileName("team/platform");
        var backSlash = PathSanitizer.SanitizeFileName(@"team\platform");

        Assert.Equal("team-platform", forwardSlash);
        Assert.Equal(forwardSlash, backSlash);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../outside")]
    [InlineData(@"..\outside")]
    [InlineData(@"\absolute\share")]
    [InlineData(@"C:\Windows\System32")]
    public void BuildContainedPath_NeutralizesTraversalAndRootedSegments(string unsafeSegment)
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "RorexAutoResume.Tests", "artifacts"));

        var result = PathSanitizer.BuildContainedPath(root, unsafeSegment, "..", "resume.pdf");

        var rootWithSeparator = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        Assert.StartsWith(rootWithSeparator, result, StringComparisonForCurrentPlatform());
        Assert.DoesNotContain(
            $"{Path.DirectorySeparatorChar}..{Path.DirectorySeparatorChar}",
            result[rootWithSeparator.Length..]);
        Assert.Equal("resume.pdf", Path.GetFileName(result));
    }

    [Fact]
    public void BuildContainedPath_ProducesSafeLeafForTraversalSpellingCollisions()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "RorexAutoResume.Tests", "collision"));

        var first = PathSanitizer.BuildContainedPath(root, "../report.pdf");
        var second = PathSanitizer.BuildContainedPath(root, @"..\report.pdf");

        Assert.Equal(first, second);
        Assert.Equal("report.pdf", Path.GetFileName(first));
        Assert.NotEqual(Path.GetFullPath(Path.Combine(root, "..", "report.pdf")), first);
    }

    [Fact]
    public void BuildResumeFileName_SanitizesPartsAndNormalizesExtension()
    {
        var result = PathSanitizer.BuildResumeFileName(
            " Acme/Corp ",
            " Platform:Lead ",
            " Ada Lovelace ",
            "DOCX");

        Assert.Equal("Acme-Corp_Platform-Lead_Ada Lovelace.docx", result);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".tar.gz")]
    [InlineData(".pdf/evil")]
    [InlineData(".abcdefghijklmnop")]
    public void BuildResumeFileName_RejectsInvalidExtensions(string extension)
    {
        Assert.Throws<ArgumentException>(
            () => PathSanitizer.BuildResumeFileName("Acme", "Engineer", "Ada Lovelace", extension));
    }

    [Fact]
    public void BuildResumeFileName_PreservesCurrentSingleDotExtensionBehavior()
    {
        Assert.Equal(
            "Acme_Engineer_Ada Lovelace",
            PathSanitizer.BuildResumeFileName("Acme", "Engineer", "Ada Lovelace", "."));
    }

    [Fact]
    public void PublicMethods_RejectInvalidLengthAndMissingPathArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PathSanitizer.SanitizeFileName("name", maximumLength: 0));
        Assert.Throws<ArgumentException>(() => PathSanitizer.BuildContainedPath(" ", "name"));
        Assert.Throws<ArgumentNullException>(() => PathSanitizer.BuildContainedPath("root", null!));
        Assert.Throws<ArgumentException>(() => PathSanitizer.BuildContainedPath("root"));
    }

    private static StringComparison StringComparisonForCurrentPlatform() =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
