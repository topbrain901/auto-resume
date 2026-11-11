using System.IO.Compression;
using System.Text;
using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Core.Models;
using RorexAutoResume.Infrastructure.Artifacts;

namespace RorexAutoResume.Tests;

public sealed class PdfFileValidatorTests
{
    [Fact]
    public void Validate_AcceptsPdfHeaderAndRejectsMalformedOrOversizedContent()
    {
        PdfFileValidator.Validate(InfrastructureTestData.PdfBytes);

        Assert.Throws<InvalidDataException>(
            () => PdfFileValidator.Validate("not-pdf!"u8.ToArray()));
        Assert.Throws<InvalidDataException>(
            () => PdfFileValidator.Validate(InfrastructureTestData.PdfBytes, maximumBytes: 8));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => PdfFileValidator.Validate(InfrastructureTestData.PdfBytes, maximumBytes: 0));
    }

    [Fact]
    public async Task ValidateFileAsync_AcceptsValidFileAndRejectsMissingOrBadHeader()
    {
        using var temporary = new TemporaryDirectory();
        var validPath = Path.Combine(temporary.Path, "valid.pdf");
        var invalidPath = Path.Combine(temporary.Path, "invalid.pdf");
        await File.WriteAllBytesAsync(validPath, InfrastructureTestData.PdfBytes);
        await File.WriteAllTextAsync(invalidPath, "definitely-not-a-pdf");

        await PdfFileValidator.ValidateFileAsync(validPath);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => PdfFileValidator.ValidateFileAsync(invalidPath));
        await Assert.ThrowsAsync<InvalidDataException>(
            () => PdfFileValidator.ValidateFileAsync(Path.Combine(temporary.Path, "missing.pdf")));
    }
}

public sealed class ArtifactPipelineTests
{
    [Fact]
    public async Task GenerateAndStore_UsesResumeJsonNameInArtifactFilenames()
    {
        using var temporary = new TemporaryDirectory();
        var pipeline = new ResumeArtifactPipeline(
            temporary.Path,
            new OpenXmlResumeDocxRenderer(),
            new HtmlCallbackPdfConverter(new FakeHtmlToPdfCallback()));
        var request = new ArtifactGenerationRequest(
            Guid.NewGuid(),
            "Citadel",
            "Software Engineer",
            InfrastructureTestData.Resume() with { Name = "Name returned by AI" });

        var result = await pipeline.GenerateAndStoreAsync(request);

        Assert.Equal(
            "Citadel_Software Engineer_Name returned by AI.docx",
            Path.GetFileName(result.DocxPath));
        Assert.Equal(
            "Citadel_Software Engineer_Name returned by AI.pdf",
            Path.GetFileName(result.Pdf.FullPath));
    }

    [Fact]
    public async Task GenerateAndStore_WritesDocxAndPdfDirectlyInOutputFolder()
    {
        using var temporary = new TemporaryDirectory();
        var callback = new FakeHtmlToPdfCallback();
        var pipeline = new ResumeArtifactPipeline(
            temporary.Path,
            new OpenXmlResumeDocxRenderer(),
            new HtmlCallbackPdfConverter(callback));
        var resume = InfrastructureTestData.Resume() with { Name = "Ada <Admin>" };
        var request = new ArtifactGenerationRequest(
            Guid.Parse("196959ba-438e-4dd7-8710-bfe38c05f077"),
            "../Acme:Corp",
            @"CON\Platform?Lead",
            resume);

        var result = await pipeline.GenerateAndStoreAsync(request);

        Assert.Equal(Path.GetFullPath(temporary.Path), result.DirectoryPath);
        AssertContained(temporary.Path, result.DocxPath);
        AssertContained(temporary.Path, result.Pdf.FullPath);
        Assert.All(
            new[] { result.DocxPath, result.Pdf.FullPath },
            path => Assert.True(File.Exists(path), $"Expected artifact file: {path}"));

        using (var docx = ZipFile.OpenRead(result.DocxPath))
        {
            var documentEntry = docx.GetEntry("word/document.xml");
            Assert.NotNull(documentEntry);
            Assert.NotNull(docx.GetEntry("word/theme/theme1.xml"));

            using var reader = new StreamReader(documentEntry!.Open(), Encoding.UTF8);
            var documentXml = await reader.ReadToEndAsync();
            Assert.Contains("168FFF", documentXml);
            Assert.Contains("<w:pBdr>", documentXml);
            Assert.Contains("<w:tab", documentXml);
            Assert.DoesNotContain("[Professional title]", documentXml);
            Assert.DoesNotContain("[bullet]", documentXml);
            Assert.DoesNotContain("Principal Engineer", documentXml);
            Assert.DoesNotContain("C# | SQLite", documentXml);
        }

        Assert.Equal(InfrastructureTestData.PdfBytes, await File.ReadAllBytesAsync(result.Pdf.FullPath));
        Assert.Equal("application/pdf", result.Pdf.MimeType);
        Assert.Equal(InfrastructureTestData.PdfBytes.LongLength, result.Pdf.ByteLength);
        Assert.Equal(64, result.Pdf.Sha256.Length);
        Assert.Contains("Ada &lt;Admin&gt;", callback.Html);
        Assert.DoesNotContain("Ada <Admin>", callback.Html);
        Assert.Contains("h1{text-align:center;font-size:20pt;color:#168fff", callback.Html);
        Assert.Contains("border-bottom:1px solid #168fff", callback.Html);
        Assert.Contains("<h2>Core Technical Skills</h2>", callback.Html);
        Assert.Contains("<a href=\"mailto:ada@example.test\">ada@example.test</a>", callback.Html);
        Assert.Contains("Engineer &nbsp;|&nbsp; Example Corp", callback.Html);
        Assert.DoesNotContain("Principal Engineer", callback.Html);
        Assert.DoesNotContain("C# | SQLite", callback.Html);

        var fileName = Path.GetFileName(result.DocxPath);
        Assert.Equal("Acme-Corp_CON-Platform-Lead_Ada -Admin.docx", fileName);
        Assert.Equal(
            "Acme-Corp_CON-Platform-Lead_Ada -Admin.pdf",
            Path.GetFileName(result.Pdf.FullPath));
        foreach (var character in Path.GetInvalidFileNameChars().Concat(['/', '\\', ':', '?']).Distinct())
        {
            Assert.DoesNotContain(character, fileName);
        }
        Assert.EndsWith(".docx", result.DocxPath);
        Assert.EndsWith(".pdf", result.Pdf.FullPath);
        Assert.Equal(result.DirectoryPath, Path.GetDirectoryName(result.DocxPath));
        Assert.Equal(result.DirectoryPath, Path.GetDirectoryName(result.Pdf.FullPath));
        Assert.Empty(Directory.GetDirectories(result.DirectoryPath));
        Assert.Empty(Directory.GetFiles(result.DirectoryPath, "*.json"));
    }

    [Fact]
    public async Task GenerateAndStore_RoutesEachLegalNameToItsConfiguredFolder()
    {
        using var temporary = new TemporaryDirectory();
        var fallback = Path.Combine(temporary.Path, "fallback");
        var hunterFolder = Path.Combine(temporary.Path, "Hunter");
        var pipeline = new ResumeArtifactPipeline(
            fallback,
            new OpenXmlResumeDocxRenderer(),
            new HtmlCallbackPdfConverter(new FakeHtmlToPdfCallback()),
            rootDirectoryResolver: legalName =>
                legalName == "Hunter Galarneau" ? hunterFolder : null);
        var request = new ArtifactGenerationRequest(
            Guid.NewGuid(),
            "Example",
            "Engineer",
            InfrastructureTestData.Resume(),
            "Hunter Galarneau");

        var result = await pipeline.GenerateAndStoreAsync(request);

        Assert.Equal(Path.GetFullPath(hunterFolder), result.DirectoryPath);
        AssertContained(hunterFolder, result.DocxPath);
        AssertContained(hunterFolder, result.Pdf.FullPath);
        Assert.Empty(Directory.GetFiles(fallback));
    }

    private static void AssertContained(string root, string candidate)
    {
        var rootPrefix = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        Assert.StartsWith(
            rootPrefix,
            Path.GetFullPath(candidate),
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);
    }

    private sealed class FakeHtmlToPdfCallback : IHtmlToPdfCallback
    {
        internal string Html { get; private set; } = string.Empty;

        public Task<ReadOnlyMemory<byte>> PrintToPdfAsync(
            string html,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Html = html;
            return Task.FromResult<ReadOnlyMemory<byte>>(InfrastructureTestData.PdfBytes);
        }
    }
}
