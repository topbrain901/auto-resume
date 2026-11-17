using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Core.Models;

namespace RorexAutoResume.Infrastructure.Artifacts;

public sealed record StoredArtifactSet(
    string DirectoryPath,
    string DocxPath,
    TailorArtifact Pdf);

public interface IStoredResumeArtifactGenerator : IResumeArtifactGenerator
{
    Task<StoredArtifactSet> GenerateAndStoreAsync(
        ArtifactGenerationRequest request,
        CancellationToken cancellationToken = default);
}

public interface IResumeDocxRenderer
{
    Task RenderAsync(
        ResumeDocument resume,
        string destinationPath,
        CancellationToken cancellationToken = default,
        ResumeAppearance? appearance = null);
}

public sealed record PdfConversionRequest(
    ResumeDocument Resume,
    string DocxPath,
    string PdfPath,
    ResumeAppearance? Appearance = null);

public interface IPdfConverter
{
    string Name { get; }
    Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default);
    Task ConvertAsync(PdfConversionRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Implemented by the WPF/WebView2 layer. Infrastructure supplies sanitized
/// HTML and expects PrintToPdf-compatible bytes in return.
/// </summary>
public interface IHtmlToPdfCallback
{
    Task<ReadOnlyMemory<byte>> PrintToPdfAsync(
        string html,
        CancellationToken cancellationToken = default);
}

public sealed record PdfConverterStatus(string Name, bool Available, string? Detail = null);
