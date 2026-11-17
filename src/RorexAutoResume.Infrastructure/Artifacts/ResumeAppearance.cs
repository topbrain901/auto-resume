using System.Globalization;

namespace RorexAutoResume.Infrastructure.Artifacts;

/// <summary>
/// Visual settings for one candidate's generated resume.
/// Defaults match the original Calibri template.
/// </summary>
public sealed record ResumeAppearance
{
    public const string DefaultFontFamily = "Calibri";

    public static ResumeAppearance Default { get; } = new();

    public string FontFamily { get; init; } = DefaultFontFamily;

    public double BodySizePoints { get; init; } = 10.5;

    public double NameSizePoints { get; init; } = 16;

    public double HeadingSizePoints { get; init; } = 11.5;

    public double RoleSizePoints { get; init; } = 11;

    public string AccentColor { get; init; } = "168FFF";

    public string TextColor { get; init; } = "1A1A1A";

    public string MutedColor { get; init; } = "444444";

    public double MarginInches { get; init; } = 0.65;

    public double LineSpacing { get; init; } = 1;

    public double SectionSpacing { get; init; } = 1;

    public string HeaderAlignment { get; init; } = "Center";

    public bool UppercaseHeadings { get; init; } = true;

    public bool HeadingUnderline { get; init; } = true;

    public bool BoldName { get; init; } = true;

    public ResumeAppearance Normalize() => this with
    {
        FontFamily = CleanFont(FontFamily),
        BodySizePoints = Clamp(BodySizePoints, 8, 14, 10.5),
        NameSizePoints = Clamp(NameSizePoints, 12, 28, 16),
        HeadingSizePoints = Clamp(HeadingSizePoints, 9, 18, 11.5),
        RoleSizePoints = Clamp(RoleSizePoints, 8, 16, 11),
        AccentColor = CleanColor(AccentColor, "168FFF"),
        TextColor = CleanColor(TextColor, "1A1A1A"),
        MutedColor = CleanColor(MutedColor, "444444"),
        MarginInches = Clamp(MarginInches, 0.4, 1.25, 0.65),
        LineSpacing = Clamp(LineSpacing, 0.9, 1.5, 1),
        SectionSpacing = Clamp(SectionSpacing, 0.6, 1.6, 1),
        HeaderAlignment = IsLeft(HeaderAlignment) ? "Left" : "Center"
    };

    public string HalfPoints(double points) =>
        Math.Clamp(
                (int)Math.Round(points * 2, MidpointRounding.AwayFromZero),
                2,
                1638)
            .ToString(CultureInfo.InvariantCulture);

    public int MarginTwips() =>
        (int)Math.Round(MarginInches * 1440, MidpointRounding.AwayFromZero);

    public int ContentWidthTwips()
    {
        var width = 12240 - (MarginTwips() * 2);
        return width < 4000 ? 4000 : width;
    }

    public bool IsLeftAligned() => IsLeft(HeaderAlignment);

    public string ToCssColor(string hex) => "#" + hex.ToLowerInvariant();

    public string ToCssPoints(double points) =>
        points.ToString("0.##", CultureInfo.InvariantCulture);

    public string ToCssFontFamily()
    {
        var quoted = FontFamily.Any(char.IsWhiteSpace) ? $"'{FontFamily}'" : FontFamily;
        return quoted + ",Arial,sans-serif";
    }

    public int ScaledSpace(int value) =>
        Math.Max(0, (int)Math.Round(value * SectionSpacing, MidpointRounding.AwayFromZero));

    public string ScaledLine(int value) =>
        Math.Max(120, (int)Math.Round(value * LineSpacing, MidpointRounding.AwayFromZero))
            .ToString(CultureInfo.InvariantCulture);

    private static bool IsLeft(string? value) =>
        string.Equals(value?.Trim(), "Left", StringComparison.OrdinalIgnoreCase);

    private static double Clamp(double value, double minimum, double maximum, double fallback)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return fallback;
        }

        if (value < minimum)
        {
            return minimum;
        }

        if (value > maximum)
        {
            return maximum;
        }

        return value;
    }

    private static string CleanFont(string? value)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length is 0 or > 80)
        {
            return DefaultFontFamily;
        }

        foreach (var character in trimmed)
        {
            if (!char.IsLetterOrDigit(character) && character is not (' ' or '-' or '.' or '\''))
            {
                return DefaultFontFamily;
            }
        }

        return trimmed;
    }

    private static string CleanColor(string? value, string fallback)
    {
        var hex = (value ?? string.Empty).Trim().TrimStart('#');
        if (hex.Length == 3 && hex.All(Uri.IsHexDigit))
        {
            hex = string.Concat(hex.Select(character => $"{character}{character}"));
        }

        return hex.Length == 6 && hex.All(Uri.IsHexDigit)
            ? hex.ToUpperInvariant()
            : fallback;
    }
}
