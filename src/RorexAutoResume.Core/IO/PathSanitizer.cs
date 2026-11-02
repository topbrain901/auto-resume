using System.Text;
using System.Text.RegularExpressions;

namespace RorexAutoResume.Core.IO;

public static partial class PathSanitizer
{
    private const int DefaultMaximumFileNameLength = 180;
    private static readonly HashSet<char> InvalidFileNameCharacters =
        ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    private static readonly HashSet<string> ReservedWindowsNames = new(
        new[]
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        },
        StringComparer.OrdinalIgnoreCase);

    public static string SanitizeFileName(
        string? value,
        string fallback = "resume",
        int maximumLength = DefaultMaximumFileNameLength)
    {
        if (maximumLength < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumLength));
        }

        var source = string.IsNullOrWhiteSpace(value) ? fallback : value;
        var builder = new StringBuilder(source.Length);
        foreach (var character in source.Normalize(NormalizationForm.FormKC))
        {
            if (character < ' ' || InvalidFileNameCharacters.Contains(character))
            {
                builder.Append('-');
            }
            else
            {
                builder.Append(character);
            }
        }

        var sanitized = RepeatedWhitespaceRegex().Replace(builder.ToString(), " ");
        sanitized = RepeatedSeparatorRegex().Replace(sanitized, "-").Trim(' ', '.', '-');
        if (sanitized.Length == 0)
        {
            sanitized = SanitizeFallback(fallback);
        }

        sanitized = TruncatePreservingExtension(sanitized, maximumLength).TrimEnd(' ', '.');
        var stem = Path.GetFileNameWithoutExtension(sanitized);
        if (ReservedWindowsNames.Contains(stem))
        {
            sanitized = $"_{sanitized}";
            sanitized = TruncatePreservingExtension(sanitized, maximumLength);
        }

        return sanitized;
    }

    public static string BuildResumeFileName(
        string? company,
        string? title,
        string? candidateName,
        string extension,
        int maximumLength = DefaultMaximumFileNameLength)
    {
        var cleanExtension = NormalizeExtension(extension);
        var companyPart = SanitizeFileName(company, "Company", maximumLength);
        var titlePart = SanitizeFileName(title, "Role", maximumLength);
        var namePart = SanitizeFileName(candidateName, "Candidate", maximumLength);
        return SanitizeFileName(
            $"{companyPart}_{titlePart}_{namePart}{cleanExtension}",
            $"Company_Role_Candidate{cleanExtension}",
            maximumLength);
    }

    /// <summary>
    /// Builds a path from sanitized relative segments and verifies that the
    /// resulting path remains below the supplied root.
    /// </summary>
    public static string BuildContainedPath(string rootDirectory, params string[] relativeSegments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentNullException.ThrowIfNull(relativeSegments);
        if (relativeSegments.Length == 0)
        {
            throw new ArgumentException("At least one relative path segment is required.", nameof(relativeSegments));
        }

        var root = Path.GetFullPath(rootDirectory);
        var safeSegments = relativeSegments
            .Select(segment => SanitizeFileName(segment, "item"))
            .ToArray();
        var candidate = Path.GetFullPath(Path.Combine([root, .. safeSegments]));
        var rootWithSeparator = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!candidate.StartsWith(rootWithSeparator, comparison))
        {
            throw new InvalidOperationException("The resulting path escapes the configured root directory.");
        }

        return candidate;
    }

    private static string NormalizeExtension(string extension)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extension);
        var clean = extension.Trim();
        if (!clean.StartsWith('.'))
        {
            clean = $".{clean}";
        }

        if (clean.Length > 16 || clean.Skip(1).Any(character => !char.IsAsciiLetterOrDigit(character)))
        {
            throw new ArgumentException("The file extension is invalid.", nameof(extension));
        }

        return clean.ToLowerInvariant();
    }

    private static string SanitizeFallback(string fallback)
    {
        var result = new string((fallback ?? "resume")
            .Where(character => character >= ' ' && !InvalidFileNameCharacters.Contains(character))
            .ToArray())
            .Trim(' ', '.', '-');
        return result.Length == 0 ? "resume" : result;
    }

    private static string TruncatePreservingExtension(string value, int maximumLength)
    {
        if (value.Length <= maximumLength)
        {
            return value;
        }

        var extension = Path.GetExtension(value);
        if (extension.Length >= maximumLength)
        {
            return value[..maximumLength];
        }

        var stemLength = maximumLength - extension.Length;
        return value[..stemLength].TrimEnd(' ', '.', '-') + extension;
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex RepeatedWhitespaceRegex();

    [GeneratedRegex(@"-{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex RepeatedSeparatorRegex();
}
