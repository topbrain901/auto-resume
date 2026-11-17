using System.Security.Cryptography;
using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Core.IO;
using RorexAutoResume.Core.Validation;

namespace RorexAutoResume.Infrastructure.Artifacts;

public sealed class ResumeArtifactPipeline : IStoredResumeArtifactGenerator
{
    private readonly string _rootDirectory;
    private readonly IResumeDocxRenderer _docxRenderer;
    private readonly IPdfConverter _pdfConverter;
    private readonly long _maximumPdfBytes;
    private readonly Func<string, string?>? _rootDirectoryResolver;
    private readonly Func<string, ResumeAppearance?>? _appearanceResolver;
    private readonly ResumeDocumentValidator _validator = new();

    public ResumeArtifactPipeline(
        string rootDirectory,
        IResumeDocxRenderer docxRenderer,
        IPdfConverter pdfConverter,
        long maximumPdfBytes = PdfFileValidator.DefaultMaximumBytes,
        Func<string, string?>? rootDirectoryResolver = null,
        Func<string, ResumeAppearance?>? appearanceResolver = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        _rootDirectory = Path.GetFullPath(rootDirectory);
        _docxRenderer = docxRenderer ?? throw new ArgumentNullException(nameof(docxRenderer));
        _pdfConverter = pdfConverter ?? throw new ArgumentNullException(nameof(pdfConverter));
        _maximumPdfBytes = maximumPdfBytes > 0
            ? maximumPdfBytes
            : throw new ArgumentOutOfRangeException(nameof(maximumPdfBytes));
        _rootDirectoryResolver = rootDirectoryResolver;
        _appearanceResolver = appearanceResolver;
        Directory.CreateDirectory(_rootDirectory);
    }

    public async Task<GeneratedArtifact> GenerateAsync(
        ArtifactGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        var stored = await GenerateAndStoreAsync(request, cancellationToken).ConfigureAwait(false);
        var bytes = await File.ReadAllBytesAsync(stored.Pdf.FullPath, cancellationToken).ConfigureAwait(false);
        return new GeneratedArtifact(stored.Pdf.FileName, stored.Pdf.MimeType, bytes);
    }

    public async Task<StoredArtifactSet> GenerateAndStoreAsync(
        ArtifactGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var validation = _validator.Validate(request.Resume);
        if (!validation.IsValid)
        {
            throw new InvalidDataException(
                "The resume is invalid: " +
                string.Join(" ", validation.Errors.Select(error => $"{error.Field}: {error.Message}")));
        }

        var configuredRoot = _rootDirectoryResolver?.Invoke(request.LegalName);
        var rootDirectory = string.IsNullOrWhiteSpace(configuredRoot)
            ? _rootDirectory
            : Path.GetFullPath(configuredRoot);
        Directory.CreateDirectory(rootDirectory);

        var baseFileName = Path.GetFileNameWithoutExtension(
            PathSanitizer.BuildResumeFileName(
                request.Company,
                request.Title,
                request.Resume.Name,
                ".pdf"));
        var docxPath = PathSanitizer.BuildContainedPath(rootDirectory, baseFileName + ".docx");
        var pdfPath = PathSanitizer.BuildContainedPath(rootDirectory, baseFileName + ".pdf");
        var stagingDirectory = PathSanitizer.BuildContainedPath(
            rootDirectory,
            ".staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDirectory);

        var stagedDocx = Path.Combine(stagingDirectory, baseFileName + ".docx");
        var stagedPdf = Path.Combine(stagingDirectory, baseFileName + ".pdf");
        try
        {
            var appearance = (_appearanceResolver?.Invoke(request.LegalName) ?? ResumeAppearance.Default).Normalize();
            await _docxRenderer.RenderAsync(
                request.Resume,
                stagedDocx,
                cancellationToken,
                appearance).ConfigureAwait(false);
            await _pdfConverter.ConvertAsync(
                new PdfConversionRequest(request.Resume, stagedDocx, stagedPdf, appearance),
                cancellationToken).ConfigureAwait(false);
            await PdfFileValidator.ValidateFileAsync(stagedPdf, _maximumPdfBytes, cancellationToken)
                .ConfigureAwait(false);

            AtomicPublish(stagedDocx, docxPath);
            AtomicPublish(stagedPdf, pdfPath);
        }
        finally
        {
            if (Directory.Exists(stagingDirectory))
            {
                Directory.Delete(stagingDirectory, recursive: true);
            }
        }

        var info = new FileInfo(pdfPath);
        var hash = await ComputeSha256Async(pdfPath, cancellationToken).ConfigureAwait(false);
        var artifact = new TailorArtifact(
            info.Name,
            info.FullName,
            "application/pdf",
            info.Length,
            hash,
            DateTimeOffset.UtcNow);
        return new StoredArtifactSet(rootDirectory, docxPath, artifact);
    }

    private static void AtomicPublish(string source, string destination)
    {
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Move(source, temporary);
            File.Move(temporary, destination, true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static async Task<string> ComputeSha256Async(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
