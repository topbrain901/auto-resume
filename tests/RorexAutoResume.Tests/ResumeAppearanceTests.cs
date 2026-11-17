using System.IO.Compression;
using System.Text;
using System.Text.Json;
using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Core.Configuration;
using RorexAutoResume.Infrastructure.Artifacts;
using RorexAutoResume.Infrastructure.Persistence;

namespace RorexAutoResume.Tests;

public sealed class ResumeAppearanceTests
{
    [Fact]
    public void Normalize_PreservesTheOriginalTemplateMeasurements()
    {
        var style = ResumeAppearance.Default.Normalize();

        Assert.Equal("Calibri", style.FontFamily);
        Assert.Equal("21", style.HalfPoints(style.BodySizePoints));
        Assert.Equal("32", style.HalfPoints(style.NameSizePoints));
        Assert.Equal("23", style.HalfPoints(style.HeadingSizePoints));
        Assert.Equal("22", style.HalfPoints(style.RoleSizePoints));
        Assert.Equal("168FFF", style.AccentColor);
        Assert.Equal(936, style.MarginTwips());
        Assert.Equal(10368, style.ContentWidthTwips());
    }

    [Fact]
    public void Normalize_ClampsInvalidValues()
    {
        var style = new ResumeAppearance
        {
            FontFamily = "Bad/Font",
            AccentColor = "#abc",
            BodySizePoints = 100,
            MarginInches = 0,
            HeaderAlignment = "left"
        }.Normalize();

        Assert.Equal("Calibri", style.FontFamily);
        Assert.Equal("AABBCC", style.AccentColor);
        Assert.Equal(14, style.BodySizePoints);
        Assert.Equal(0.4, style.MarginInches);
        Assert.True(style.IsLeftAligned());
    }

    [Fact]
    public async Task Render_WritesTheCandidateStyleIntoTheDocx()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "styled.docx");
        var appearance = new ResumeAppearance
        {
            FontFamily = "Georgia",
            AccentColor = "AA11BB",
            MarginInches = 1,
            HeaderAlignment = "Left",
            HeadingUnderline = false,
            UppercaseHeadings = false
        };

        await new OpenXmlResumeDocxRenderer().RenderAsync(
            InfrastructureTestData.Resume(),
            path,
            appearance: appearance);

        var documentXml = await ReadDocumentXmlAsync(path);
        Assert.Contains("Georgia", documentXml);
        Assert.Contains("AA11BB", documentXml);
        Assert.Contains("w:top=\"1440\"", documentXml);
        Assert.Contains("w:val=\"left\"", documentXml);
        Assert.DoesNotContain("<w:pBdr>", documentXml);
        Assert.Contains("Professional Summary", documentXml);
        Assert.DoesNotContain("PROFESSIONAL SUMMARY", documentXml);
    }

    [Fact]
    public async Task Pipeline_UsesTheAppearanceResolvedForTheLegalName()
    {
        using var temporary = new TemporaryDirectory();
        var callback = new RecordingHtmlCallback();
        var pipeline = new ResumeArtifactPipeline(
            temporary.Path,
            new OpenXmlResumeDocxRenderer(),
            new HtmlCallbackPdfConverter(callback),
            appearanceResolver: legalName => legalName == "Ada Lovelace"
                ? new ResumeAppearance { AccentColor = "AA11BB", FontFamily = "Georgia" }
                : null);
        var request = new ArtifactGenerationRequest(
            Guid.NewGuid(),
            "Example",
            "Engineer",
            InfrastructureTestData.Resume(),
            "Ada Lovelace");

        var result = await pipeline.GenerateAndStoreAsync(request);

        var documentXml = await ReadDocumentXmlAsync(result.DocxPath);
        Assert.Contains("AA11BB", documentXml);
        Assert.Contains("Georgia", documentXml);
        Assert.Contains("color:#aa11bb", callback.Html);
        Assert.Contains("font-family:Georgia,Arial,sans-serif", callback.Html);
    }

    [Fact]
    public async Task InfrastructureSettings_RoundTripsCandidateAppearance()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "infrastructure-settings.json");
        var store = new JsonInfrastructureAppSettingsStore(path);
        var appearance = new ResumeAppearance
        {
            FontFamily = "Georgia",
            AccentColor = "AA11BB",
            HeaderAlignment = "Left"
        };
        await store.SaveAsync(new InfrastructureAppSettings
        {
            Runtime = new AutoResumeSettings
            {
                DataDirectory = temporary.Path,
                ArtifactDirectory = temporary.Path,
                WorkerExecutablePath = "RorexAutoResume.App.exe",
                MaxConcurrentJobs = 1
            },
            ChatGptProjectUrl = "https://chatgpt.com/g/test/project",
            CandidateProjects =
            [
                new CandidateProjectSettings
                {
                    LegalName = "Hunter Galarneau",
                    ChatGptProjectUrl = "https://chatgpt.com/g/hunter/project",
                    ArtifactDirectory = Path.Combine(temporary.Path, "Hunter"),
                    Appearance = appearance
                }
            ],
            SharedWebViewUserDataDirectory = Path.Combine(temporary.Path, "WebView2")
        });

        var loaded = await store.LoadAsync();

        Assert.NotNull(loaded);
        var saved = Assert.Single(loaded.CandidateProjects).Appearance;
        Assert.NotNull(saved);
        Assert.Equal("Georgia", saved.FontFamily);
        Assert.Equal("AA11BB", saved.AccentColor);
        Assert.Equal("Left", saved.HeaderAlignment);
    }

    private static async Task<string> ReadDocumentXmlAsync(string path)
    {
        using var docx = ZipFile.OpenRead(path);
        var entry = docx.GetEntry("word/document.xml");
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    private sealed class RecordingHtmlCallback : IHtmlToPdfCallback
    {
        public string Html { get; private set; } = string.Empty;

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
