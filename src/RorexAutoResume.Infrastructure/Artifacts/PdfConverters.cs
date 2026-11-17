using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using RorexAutoResume.Core.Models;

namespace RorexAutoResume.Infrastructure.Artifacts;

public static class PdfFileValidator
{
    public const long DefaultMaximumBytes = 6L * 1024 * 1024;

    public static void Validate(ReadOnlySpan<byte> bytes, long maximumBytes = DefaultMaximumBytes)
    {
        if (maximumBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        }

        if (bytes.Length < 8 || !bytes[..5].SequenceEqual("%PDF-"u8))
        {
            throw new InvalidDataException("The converter did not produce a valid PDF header.");
        }

        if (bytes.Length > maximumBytes)
        {
            throw new InvalidDataException($"The PDF exceeds the {maximumBytes} byte limit.");
        }
    }

    public static async Task ValidateFileAsync(
        string path,
        long maximumBytes = DefaultMaximumBytes,
        CancellationToken cancellationToken = default)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < 8 || info.Length > maximumBytes)
        {
            throw new InvalidDataException("The PDF is missing, empty, or exceeds the configured limit.");
        }

        var header = new byte[5];
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            4 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var read = await stream.ReadAsync(header, cancellationToken).ConfigureAwait(false);
        if (read != header.Length || !header.AsSpan().SequenceEqual("%PDF-"u8))
        {
            throw new InvalidDataException("The converter did not produce a valid PDF header.");
        }
    }
}

public sealed class LayeredPdfConverter : IPdfConverter
{
    private readonly IReadOnlyList<IPdfConverter> _converters;
    private readonly long _maximumBytes;

    public LayeredPdfConverter(IEnumerable<IPdfConverter> converters, long maximumBytes = PdfFileValidator.DefaultMaximumBytes)
    {
        _converters = converters?.ToArray() ?? throw new ArgumentNullException(nameof(converters));
        if (_converters.Count == 0)
        {
            throw new ArgumentException("At least one PDF converter is required.", nameof(converters));
        }

        _maximumBytes = maximumBytes > 0 ? maximumBytes : throw new ArgumentOutOfRangeException(nameof(maximumBytes));
    }

    public string Name => "Layered PDF conversion";

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        foreach (var converter in _converters)
        {
            if (await converter.IsAvailableAsync(cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<IReadOnlyList<PdfConverterStatus>> GetStatusAsync(
        CancellationToken cancellationToken = default)
    {
        var results = new List<PdfConverterStatus>(_converters.Count);
        foreach (var converter in _converters)
        {
            try
            {
                results.Add(new(converter.Name, await converter.IsAvailableAsync(cancellationToken).ConfigureAwait(false)));
            }
            catch (Exception exception)
            {
                results.Add(new(converter.Name, false, exception.Message));
            }
        }

        return results;
    }

    public async Task ConvertAsync(PdfConversionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var failures = new List<string>();
        foreach (var converter in _converters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!await converter.IsAvailableAsync(cancellationToken).ConfigureAwait(false))
                {
                    failures.Add($"{converter.Name}: unavailable");
                    continue;
                }

                if (File.Exists(request.PdfPath))
                {
                    File.Delete(request.PdfPath);
                }

                await converter.ConvertAsync(request, cancellationToken).ConfigureAwait(false);
                await PdfFileValidator.ValidateFileAsync(request.PdfPath, _maximumBytes, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                failures.Add($"{converter.Name}: {SanitizeFailure(exception.Message)}");
            }
        }

        throw new InvalidOperationException(
            "No PDF converter succeeded. " + string.Join(" | ", failures));
    }

    private static string SanitizeFailure(string message)
    {
        var sanitized = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return sanitized.Length > 200 ? sanitized[..200] : sanitized;
    }
}

public sealed class WordComPdfConverter : IPdfConverter
{
    private static readonly SemaphoreSlim ConversionLock = new(1, 1);
    private const int MaximumAttempts = 3;

    public string Name => "Microsoft Word";

    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
        {
            return Task.FromResult(false);
        }

        return Task.FromResult(Type.GetTypeFromProgID("Word.Application", throwOnError: false) is not null);
    }

    public async Task ConvertAsync(PdfConversionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Microsoft Word conversion is Windows-only.");
        }

        await ConversionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Exception? lastFailure = null;
            for (var attempt = 1; attempt <= MaximumAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var workingDirectory = Path.Combine(
                    Path.GetTempPath(),
                    "RorexAutoResume",
                    "word-conversion",
                    Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workingDirectory);
                var workingDocx = Path.Combine(workingDirectory, "resume.docx");
                var workingPdf = Path.Combine(workingDirectory, "resume.pdf");
                try
                {
                    // Word can retain stale ownership state for a DOCX path after
                    // another Office process or shell preview touched it. Export
                    // an isolated copy so that lock state cannot collide with
                    // this job's staged/final artifact paths.
                    File.Copy(Path.GetFullPath(request.DocxPath), workingDocx, overwrite: false);
                    await RunOnStaThreadAsync(
                        () => ConvertWithWord(workingDocx, workingPdf, cancellationToken))
                        .ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(workingPdf, Path.GetFullPath(request.PdfPath), overwrite: true);
                    return;
                }
                catch (Exception exception) when (
                    attempt < MaximumAttempts &&
                    exception is COMException or IOException)
                {
                    lastFailure = exception;
                    await Task.Delay(TimeSpan.FromMilliseconds(750 * attempt), cancellationToken)
                        .ConfigureAwait(false);
                }
                finally
                {
                    TryDeleteDirectory(workingDirectory);
                }
            }

            throw lastFailure ?? new InvalidOperationException("Microsoft Word PDF conversion failed.");
        }
        finally
        {
            ConversionLock.Release();
        }
    }

    private static void ConvertWithWord(
        string docxPath,
        string pdfPath,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Microsoft Word conversion is Windows-only.");
        }

        object? applicationObject = null;
        object? documentsObject = null;
        object? documentObject = null;
        try
        {
            var type = Type.GetTypeFromProgID("Word.Application", throwOnError: true)!;
            applicationObject = Activator.CreateInstance(type)
                ?? throw new InvalidOperationException("Microsoft Word could not be started.");
            dynamic application = applicationObject;
            application.Visible = false;
            application.DisplayAlerts = 0;
            documentsObject = application.Documents;
            dynamic documents = documentsObject;
            documentObject = documents.Open(
                Path.GetFullPath(docxPath),
                ConfirmConversions: false,
                ReadOnly: true,
                AddToRecentFiles: false,
                Revert: false,
                Visible: false,
                OpenAndRepair: true,
                NoEncodingDialog: true);
            dynamic document = documentObject;
            cancellationToken.ThrowIfCancellationRequested();
            document.ExportAsFixedFormat(Path.GetFullPath(pdfPath), 17);
        }
        finally
        {
            if (documentObject is not null && Marshal.IsComObject(documentObject))
            {
                try
                {
                    ((dynamic)documentObject).Close(0);
                }
                catch
                {
                }

                Marshal.FinalReleaseComObject(documentObject);
            }

            if (documentsObject is not null && Marshal.IsComObject(documentsObject))
            {
                Marshal.FinalReleaseComObject(documentsObject);
            }

            if (applicationObject is not null && Marshal.IsComObject(applicationObject))
            {
                try
                {
                    ((dynamic)applicationObject).Quit(0);
                }
                catch
                {
                }

                Marshal.FinalReleaseComObject(applicationObject);
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static Task RunOnStaThreadAsync(Action action)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("STA conversion is Windows-only.");
        }

        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                completion.SetResult();
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        })
        {
            IsBackground = true,
            Name = "Rorex Word PDF converter"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }
}

public sealed class LibreOfficePdfConverter : IPdfConverter
{
    private readonly string? _configuredPath;

    public LibreOfficePdfConverter(string? executablePath = null) => _configuredPath = executablePath;

    public string Name => "LibreOffice";

    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(ResolveExecutable() is not null);
    }

    public async Task ConvertAsync(PdfConversionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var executable = ResolveExecutable()
            ?? throw new FileNotFoundException("LibreOffice was not found.");
        var outputDirectory = Path.GetDirectoryName(Path.GetFullPath(request.PdfPath))!;
        Directory.CreateDirectory(outputDirectory);
        var generatedPath = Path.Combine(outputDirectory, Path.GetFileNameWithoutExtension(request.DocxPath) + ".pdf");
        if (File.Exists(generatedPath))
        {
            File.Delete(generatedPath);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        startInfo.ArgumentList.Add("--headless");
        startInfo.ArgumentList.Add("--convert-to");
        startInfo.ArgumentList.Add("pdf");
        startInfo.ArgumentList.Add("--outdir");
        startInfo.ArgumentList.Add(outputDirectory);
        startInfo.ArgumentList.Add(Path.GetFullPath(request.DocxPath));

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("LibreOffice could not be started.");
        using var cancellationRegistration = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        });
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        if (process.ExitCode != 0 || !File.Exists(generatedPath))
        {
            throw new InvalidOperationException(
                $"LibreOffice exited with code {process.ExitCode}: {stderr}");
        }

        if (!Path.GetFullPath(generatedPath).Equals(
                Path.GetFullPath(request.PdfPath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            File.Move(generatedPath, request.PdfPath, true);
        }
    }

    private string? ResolveExecutable()
    {
        if (!string.IsNullOrWhiteSpace(_configuredPath) && File.Exists(_configuredPath))
        {
            return Path.GetFullPath(_configuredPath);
        }

        var candidates = new[]
        {
            Environment.ExpandEnvironmentVariables(@"%ProgramFiles%\LibreOffice\program\soffice.exe"),
            Environment.ExpandEnvironmentVariables(@"%ProgramFiles(x86)%\LibreOffice\program\soffice.exe")
        };
        return candidates.FirstOrDefault(File.Exists);
    }
}

public sealed class HtmlCallbackPdfConverter : IPdfConverter
{
    private readonly IHtmlToPdfCallback? _callback;

    public HtmlCallbackPdfConverter(IHtmlToPdfCallback? callback) => _callback = callback;

    public string Name => "WebView HTML";

    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_callback is not null);
    }

    public async Task ConvertAsync(PdfConversionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var callback = _callback
            ?? throw new InvalidOperationException("The UI has not supplied a WebView PDF callback.");
        var bytes = await callback.PrintToPdfAsync(
            ResumeHtmlRenderer.Render(request.Resume, request.Appearance),
            cancellationToken).ConfigureAwait(false);
        PdfFileValidator.Validate(bytes.Span);
        await File.WriteAllBytesAsync(request.PdfPath, bytes.ToArray(), cancellationToken).ConfigureAwait(false);
    }
}

public static class ResumeHtmlRenderer
{
    public static string Render(ResumeDocument resume, ResumeAppearance? appearance = null)
    {
        var value = resume.Normalize();
        var style = (appearance ?? ResumeAppearance.Default).Normalize();
        var accent = style.ToCssColor(style.AccentColor);
        var text = style.ToCssColor(style.TextColor);
        var muted = style.ToCssColor(style.MutedColor);
        var align = style.IsLeftAligned() ? "left" : "center";
        var headingCase = style.UppercaseHeadings ? "text-transform:uppercase;" : string.Empty;
        var headingBorder = style.HeadingUnderline
            ? $"border-bottom:1px solid {accent};"
            : string.Empty;
        var nameWeight = style.BoldName ? "700" : "400";
        var lineHeight = (1.2 * style.LineSpacing).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        var margin = style.MarginInches.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        var builder = new StringBuilder("<!doctype html><html><head><meta charset=\"utf-8\"><style>");
        builder.Append(
            $"@page{{size:letter;margin:{margin}in}}body{{font-family:{style.ToCssFontFamily()};font-size:{style.ToCssPoints(style.BodySizePoints)}pt;line-height:{lineHeight};color:{text}}}");
        builder.Append(
            $"h1{{text-align:{align};font-size:{style.ToCssPoints(style.NameSizePoints)}pt;color:{accent};font-weight:{nameWeight};margin:0}}");
        builder.Append(
            $".contact{{text-align:{align};color:{muted};margin:{Px(2, style)}px 0 {Px(8, style)}px}}.contact a{{color:{accent};text-decoration:underline}}");
        builder.Append("h2{").Append(headingCase);
        builder.Append(
            $"font-size:{style.ToCssPoints(style.HeadingSizePoints)}pt;color:{accent};{headingBorder}margin:{Px(9, style)}px 0 {Px(4, style)}px;padding-bottom:2px}}");
        builder.Append(
            $"p{{margin:0 0 {Px(4, style)}px}}ul{{margin:{Px(2, style)}px 0 {Px(5, style)}px;padding-left:20px}}");
        builder.Append(
            $".role{{display:flex;justify-content:space-between;gap:16px;font-weight:700;font-size:{style.ToCssPoints(style.RoleSizePoints)}pt;margin-top:{Px(7, style)}px}}");
        builder.Append(
            $".dates{{white-space:nowrap;font-weight:400;color:{muted}}}.label{{font-weight:700}}");
        builder.Append("</style></head><body>");
        builder.Append("<h1>").Append(Encode(value.Name)).Append("</h1>");
        if (value.Contact.Length > 0)
        {
            builder.Append("<p class=\"contact\">").Append(Contact(value.Contact)).Append("</p>");
        }

        if (value.Summary.Count > 0)
        {
            builder.Append("<h2>Professional Summary</h2><p>")
                .Append(Marked(string.Join(" ", value.Summary))).Append("</p>");
        }

        if (value.CoreSkills.Count > 0)
        {
            builder.Append("<h2>Core Technical Skills</h2>");
            foreach (var skill in value.CoreSkills)
            {
                builder.Append("<p><strong>").Append(Encode(skill.Category))
                    .Append(": </strong>").Append(Marked(skill.Items)).Append("</p>");
            }
        }

        if (value.Experience.Count > 0)
        {
            builder.Append("<h2>Work Experience</h2>");
            foreach (var job in value.Experience)
            {
                var role = job.DisplayRole.Length > 0 ? job.DisplayRole : job.Role;
                var company = job.Company.Length > 0 ? job.Company : job.CompanyLine;
                var heading = new[] { role, company }
                    .Where(text => text.Length > 0)
                    .Select(Encode);
                builder.Append("<p class=\"role\"><span>")
                    .Append(string.Join(" &nbsp;|&nbsp; ", heading));
                if (job.Company.Length > 0 && job.Location.Length > 0)
                {
                    builder.Append(" — ").Append(Encode(job.Location));
                }
                builder.Append("</span>");
                if (job.Dates.Length > 0)
                {
                    builder.Append("<span class=\"dates\">").Append(Encode(job.Dates)).Append("</span>");
                }
                builder.Append("</p>");

                AddLabeled(builder, "Role Summary:", job.RoleDescription);
                AddLabeled(builder, "Technologies:", job.Technologies);
                if (job.Bullets.Count > 0)
                {
                    builder.Append("<ul>");
                    foreach (var bullet in job.Bullets)
                    {
                        builder.Append("<li>").Append(Marked(bullet)).Append("</li>");
                    }

                    builder.Append("</ul>");
                }
            }
        }

        if (value.Education.Count > 0)
        {
            builder.Append("<h2>Education</h2>");
            foreach (var education in value.Education)
            {
                builder.Append("<p><strong>").Append(Encode(education.Degree)).Append("</strong></p>");
                builder.Append("<p>").Append(Encode(string.Join(
                    " | ",
                    new[] { education.School, education.Location, education.Dates }.Where(text => text.Length > 0))))
                    .Append("</p>");
            }
        }

        return builder.Append("</body></html>").ToString();
    }

    private static int Px(double value, ResumeAppearance style) =>
        Math.Max(0, (int)Math.Round(value * style.SectionSpacing, MidpointRounding.AwayFromZero));

    private static string Contact(string value)
    {
        var parts = value.Split(
            '|',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(" | ", parts.Select(part =>
            part.Contains('@', StringComparison.Ordinal) && !part.Any(char.IsWhiteSpace)
                ? $"<a href=\"mailto:{Encode(part)}\">{Encode(part)}</a>"
                : Encode(part)));
    }

    private static void AddLabeled(StringBuilder builder, string label, string value)
    {
        if (value.Length > 0)
        {
            builder.Append("<p><span class=\"label\">").Append(label)
                .Append("</span> ").Append(Marked(value)).Append("</p>");
        }
    }

    private static string Marked(string value)
    {
        var encoded = Encode(value);
        var parts = encoded.Split("**");
        if (parts.Length < 3)
        {
            return encoded;
        }

        var builder = new StringBuilder();
        for (var index = 0; index < parts.Length; index++)
        {
            if (index % 2 == 1)
            {
                builder.Append("<strong>").Append(parts[index]).Append("</strong>");
            }
            else
            {
                builder.Append(parts[index]);
            }
        }

        return builder.ToString();
    }

    private static string Encode(string value) => WebUtility.HtmlEncode(value);
}
