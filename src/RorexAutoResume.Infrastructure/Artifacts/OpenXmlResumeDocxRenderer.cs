using System.Reflection;
using System.Threading;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using RorexAutoResume.Core.Models;

namespace RorexAutoResume.Infrastructure.Artifacts;

public sealed class OpenXmlResumeDocxRenderer : IResumeDocxRenderer
{
    private const string TemplateResourceName =
        "RorexAutoResume.Infrastructure.Templates.Btemp.docx";

    private static readonly AsyncLocal<ResumeAppearance?> ActiveAppearance = new();
    private static readonly AsyncLocal<int?> ActiveContentWidth = new();

    private static ResumeAppearance Style =>
        ActiveAppearance.Value ?? ResumeAppearance.Default;

    public async Task RenderAsync(
        ResumeDocument resume,
        string destinationPath,
        CancellationToken cancellationToken = default,
        ResumeAppearance? appearance = null)
    {
        ArgumentNullException.ThrowIfNull(resume);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        cancellationToken.ThrowIfCancellationRequested();

        var previous = ActiveAppearance.Value;
        var previousWidth = ActiveContentWidth.Value;
        ActiveAppearance.Value = (appearance ?? ResumeAppearance.Default).Normalize();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationPath))!);
            await CopyTemplateAsync(destinationPath, cancellationToken);

            using var document = WordprocessingDocument.Open(destinationPath, true);
            var main = document.MainDocumentPart
                ?? throw new InvalidDataException("The resume template has no main document part.");
            var body = main.Document.Body
                ?? throw new InvalidDataException("The resume template has no document body.");
            var sectionProperties = body.GetFirstChild<SectionProperties>()?.CloneNode(true) as SectionProperties
                ?? CreateDefaultSectionProperties();
            ApplyPageSetup(sectionProperties);

            body.RemoveAllChildren();
            var normalized = resume.Normalize();
            AddHeader(main, body, normalized);
            AddSummary(body, normalized);
            AddSkills(body, normalized);
            AddExperience(body, normalized, cancellationToken);
            AddEducation(body, normalized);
            body.Append(sectionProperties);
            main.Document.Save();
        }
        finally
        {
            ActiveAppearance.Value = previous;
            ActiveContentWidth.Value = previousWidth;
        }
    }

    private static JustificationValues HeaderAlignment() =>
        Style.IsLeftAligned()
            ? JustificationValues.Left
            : JustificationValues.Center;

    private static void ApplyPageSetup(SectionProperties sectionProperties)
    {
        var margin = Style.MarginTwips();
        var pageMargin = sectionProperties.GetFirstChild<PageMargin>();
        if (pageMargin is null)
        {
            pageMargin = new PageMargin
            {
                Header = 720U,
                Footer = 720U,
                Gutter = 0U
            };
            sectionProperties.Append(pageMargin);
        }

        pageMargin.Top = margin;
        pageMargin.Bottom = margin;
        pageMargin.Left = (uint)margin;
        pageMargin.Right = (uint)margin;

        var pageWidth = (int)(sectionProperties.GetFirstChild<PageSize>()?.Width?.Value ?? 12240U);
        var content = pageWidth - (margin * 2);
        ActiveContentWidth.Value = content < 4000 ? 4000 : content;
    }

    private static async Task CopyTemplateAsync(
        string destinationPath,
        CancellationToken cancellationToken)
    {
        await using var template = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream(TemplateResourceName)
            ?? throw new InvalidOperationException(
                $"Embedded resume template '{TemplateResourceName}' was not found.");
        await using var destination = new FileStream(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true);
        await template.CopyToAsync(destination, cancellationToken);
    }

    private static void AddHeader(
        MainDocumentPart main,
        Body body,
        ResumeDocument resume)
    {
        var name = CreateParagraph(
            alignment: HeaderAlignment(),
            after: 0,
            line: Style.ScaledLine(240));
        name.Append(CreateRun(
            resume.Name,
            bold: Style.BoldName,
            size: Style.HalfPoints(Style.NameSizePoints),
            color: Style.AccentColor));
        body.Append(name);

        if (!string.IsNullOrWhiteSpace(resume.Contact))
        {
            var contact = CreateParagraph(
                alignment: HeaderAlignment(),
                after: Style.ScaledSpace(80),
                line: Style.ScaledLine(240));
            var parts = resume.Contact
                .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            for (var index = 0; index < parts.Length; index++)
            {
                if (index > 0)
                {
                    contact.Append(CreateRun(" | ", color: Style.MutedColor));
                }

                var part = parts[index];
                if (LooksLikeEmailAddress(part))
                {
                    var relationship = main.AddHyperlinkRelationship(
                        new Uri($"mailto:{part}", UriKind.Absolute),
                        isExternal: true);
                    contact.Append(new Hyperlink(
                        CreateRun(
                            part,
                            color: Style.AccentColor,
                            underline: true))
                    {
                        Id = relationship.Id
                    });
                }
                else
                {
                    contact.Append(CreateRun(part, color: Style.MutedColor));
                }
            }

            body.Append(contact);
        }
    }

    private static void AddSummary(Body body, ResumeDocument resume)
    {
        if (resume.Summary.Count == 0)
        {
            return;
        }

        body.Append(CreateSectionHeading("Professional Summary"));
        body.Append(CreateMarkedParagraph(string.Join(" ", resume.Summary), after: Style.ScaledSpace(40)));
    }

    private static void AddSkills(Body body, ResumeDocument resume)
    {
        if (resume.CoreSkills.Count == 0)
        {
            return;
        }

        body.Append(CreateSectionHeading("Core Technical Skills"));
        foreach (var skill in resume.CoreSkills)
        {
            var paragraph = CreateParagraph(after: Style.ScaledSpace(20), line: Style.ScaledLine(228));
            paragraph.Append(CreateRun($"{skill.Category}: ", bold: true));
            AppendMarkedRuns(paragraph, skill.Items);
            body.Append(paragraph);
        }
    }

    private static void AddExperience(
        Body body,
        ResumeDocument resume,
        CancellationToken cancellationToken)
    {
        if (resume.Experience.Count == 0)
        {
            return;
        }

        body.Append(CreateSectionHeading("Work Experience"));
        foreach (var experience in resume.Experience)
        {
            cancellationToken.ThrowIfCancellationRequested();
            body.Append(CreateExperienceHeader(experience));

            if (!string.IsNullOrWhiteSpace(experience.RoleDescription))
            {
                body.Append(CreateLabeledParagraph("Role Summary:", experience.RoleDescription));
            }

            if (!string.IsNullOrWhiteSpace(experience.Technologies))
            {
                body.Append(CreateLabeledParagraph("Technologies:", experience.Technologies));
            }

            foreach (var bullet in experience.Bullets.Where(value => !string.IsNullOrWhiteSpace(value)))
            {
                var paragraph = CreateParagraph(
                    after: Style.ScaledSpace(20),
                    line: Style.ScaledLine(240),
                    leftIndent: "475",
                    styleId: "ListParagraph",
                    numberingId: 2);
                AppendMarkedRuns(paragraph, bullet);
                body.Append(paragraph);
            }
        }
    }

    private static Paragraph CreateExperienceHeader(ResumeExperience experience)
    {
        var paragraph = CreateParagraph(
            before: Style.ScaledSpace(120),
            after: Style.ScaledSpace(20),
            line: Style.ScaledLine(276),
            lineRule: LineSpacingRuleValues.AtLeast,
            keepWithNext: true,
            keepLinesTogether: true,
            rightTabPosition: ActiveContentWidth.Value ?? Style.ContentWidthTwips());

        var role = string.IsNullOrWhiteSpace(experience.DisplayRole)
            ? experience.Role
            : experience.DisplayRole;
        paragraph.Append(CreateRun(
            role,
            bold: true,
            size: Style.HalfPoints(Style.RoleSizePoints),
            color: Style.TextColor));

        var useStructuredCompany = !string.IsNullOrWhiteSpace(experience.Company);
        var companyLine = useStructuredCompany
            ? experience.Company
            : experience.CompanyLine;
        if (!string.IsNullOrWhiteSpace(companyLine))
        {
            if (!string.IsNullOrWhiteSpace(role))
            {
                paragraph.Append(CreateRun(
                    "  |  ",
                    size: Style.HalfPoints(Style.RoleSizePoints),
                    color: Style.TextColor));
            }

            paragraph.Append(CreateRun(
                companyLine,
                bold: useStructuredCompany,
                size: Style.HalfPoints(Style.RoleSizePoints),
                color: Style.TextColor));
        }

        if (useStructuredCompany && !string.IsNullOrWhiteSpace(experience.Location))
        {
            paragraph.Append(CreateRun(
                $" — {experience.Location}",
                size: Style.HalfPoints(Style.RoleSizePoints),
                color: Style.TextColor));
        }

        var showDates = !string.IsNullOrWhiteSpace(experience.Dates)
            && (useStructuredCompany ||
                !companyLine.Contains(experience.Dates, StringComparison.OrdinalIgnoreCase));
        if (showDates)
        {
            paragraph.Append(new Run(
                CreateRunProperties(color: Style.MutedColor),
                new TabChar(),
                new Text(experience.Dates)
                {
                    Space = SpaceProcessingModeValues.Preserve
                }));
        }

        return paragraph;
    }

    private static void AddEducation(Body body, ResumeDocument resume)
    {
        if (resume.Education.Count == 0)
        {
            return;
        }

        body.Append(CreateSectionHeading("Education"));
        foreach (var education in resume.Education)
        {
            if (!string.IsNullOrWhiteSpace(education.Degree))
            {
                body.Append(CreateTextParagraph(
                    education.Degree,
                    bold: true,
                    before: Style.ScaledSpace(120),
                    after: Style.ScaledSpace(20)));
            }

            var details = string.Join(
                " | ",
                new[] { education.School, education.Location, education.Dates }
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
            if (details.Length > 0)
            {
                body.Append(CreateTextParagraph(details, after: Style.ScaledSpace(40)));
            }
        }
    }

    private static Paragraph CreateSectionHeading(string text)
    {
        var paragraph = CreateParagraph(
            before: Style.ScaledSpace(100),
            after: Style.ScaledSpace(40),
            line: Style.ScaledLine(276),
            lineRule: LineSpacingRuleValues.AtLeast,
            keepWithNext: true,
            keepLinesTogether: true,
            addBottomBorder: Style.HeadingUnderline);
        paragraph.Append(CreateRun(
            Style.UppercaseHeadings ? text.ToUpperInvariant() : text,
            bold: true,
            size: Style.HalfPoints(Style.HeadingSizePoints),
            color: Style.AccentColor));
        return paragraph;
    }

    private static Paragraph CreateLabeledParagraph(string label, string text)
    {
        var paragraph = CreateParagraph(after: Style.ScaledSpace(40), line: Style.ScaledLine(240));
        paragraph.Append(CreateRun(label + " ", bold: true));
        AppendMarkedRuns(paragraph, text);
        return paragraph;
    }

    private static Paragraph CreateTextParagraph(
        string text,
        bool bold = false,
        string? size = null,
        JustificationValues? alignment = null,
        int? before = null,
        int? after = null,
        string? color = null,
        bool keepWithNext = false)
    {
        var paragraph = CreateParagraph(
            alignment,
            before,
            after,
            Style.ScaledLine(240),
            keepWithNext: keepWithNext);
        paragraph.Append(CreateRun(text, bold, size, color));
        return paragraph;
    }

    private static Paragraph CreateMarkedParagraph(string text, int? after = null)
    {
        var paragraph = CreateParagraph(after: after, line: Style.ScaledLine(240));
        AppendMarkedRuns(paragraph, text);
        return paragraph;
    }

    private static Paragraph CreateParagraph(
        JustificationValues? alignment = null,
        int? before = null,
        int? after = null,
        string? line = null,
        string? leftIndent = null,
        string? styleId = null,
        bool keepWithNext = false,
        bool keepLinesTogether = false,
        int? numberingId = null,
        int? rightTabPosition = null,
        bool addBottomBorder = false,
        LineSpacingRuleValues? lineRule = null)
    {
        var properties = new ParagraphProperties();
        if (!string.IsNullOrWhiteSpace(styleId))
        {
            properties.Append(new ParagraphStyleId { Val = styleId });
        }

        if (keepWithNext)
        {
            properties.Append(new KeepNext());
        }

        if (keepLinesTogether)
        {
            properties.Append(new KeepLines());
        }

        if (numberingId is not null)
        {
            properties.Append(new NumberingProperties(
                new NumberingLevelReference { Val = 0 },
                new NumberingId { Val = numberingId }));
        }

        if (addBottomBorder)
        {
            properties.Append(new ParagraphBorders(
                new BottomBorder
                {
                    Val = BorderValues.Single,
                    Size = 8U,
                    Space = 1U,
                    Color = Style.AccentColor
                }));
        }

        if (rightTabPosition is not null)
        {
            properties.Append(new Tabs(
                new TabStop
                {
                    Val = TabStopValues.Right,
                    Position = rightTabPosition
                }));
        }

        if (before is not null || after is not null || line is not null)
        {
            properties.Append(new SpacingBetweenLines
            {
                Before = before?.ToString(),
                After = after?.ToString(),
                Line = line,
                LineRule = lineRule ?? LineSpacingRuleValues.Auto
            });
        }

        if (leftIndent is not null)
        {
            properties.Append(new Indentation { Left = leftIndent });
        }

        if (alignment is { } justification)
        {
            properties.Append(new Justification { Val = justification });
        }

        return new Paragraph(properties);
    }

    private static Run CreateRun(
        string? text,
        bool bold = false,
        string? size = null,
        string? color = null,
        bool underline = false) =>
        new(
            CreateRunProperties(bold, size, color, underline),
            new Text(text ?? string.Empty) { Space = SpaceProcessingModeValues.Preserve });

    private static RunProperties CreateRunProperties(
        bool bold = false,
        string? size = null,
        string? color = null,
        bool underline = false)
    {
        size ??= Style.HalfPoints(Style.BodySizePoints);
        color ??= Style.TextColor;
        var font = Style.FontFamily;
        var properties = new RunProperties(
            new RunFonts
            {
                Ascii = font,
                EastAsia = font,
                HighAnsi = font,
                ComplexScript = font
            },
            new Color { Val = color },
            new FontSize { Val = size },
            new FontSizeComplexScript { Val = size });
        if (bold)
        {
            properties.Append(new Bold(), new BoldComplexScript());
        }

        if (underline)
        {
            properties.Append(new Underline { Val = UnderlineValues.Single });
        }

        return properties;
    }

    private static void AppendMarkedRuns(Paragraph paragraph, string? text)
    {
        var source = text ?? string.Empty;
        var position = 0;
        while (position < source.Length)
        {
            var opening = source.IndexOf("**", position, StringComparison.Ordinal);
            if (opening < 0)
            {
                paragraph.Append(CreateRun(source[position..]));
                return;
            }

            if (opening > position)
            {
                paragraph.Append(CreateRun(source[position..opening]));
            }

            var closing = source.IndexOf("**", opening + 2, StringComparison.Ordinal);
            if (closing < 0)
            {
                paragraph.Append(CreateRun(source[opening..]));
                return;
            }

            paragraph.Append(CreateRun(source[(opening + 2)..closing], bold: true));
            position = closing + 2;
        }

        if (source.Length == 0)
        {
            paragraph.Append(CreateRun(string.Empty));
        }
    }

    private static bool LooksLikeEmailAddress(string value) =>
        value.Contains('@', StringComparison.Ordinal)
        && !value.Any(char.IsWhiteSpace);

    private static SectionProperties CreateDefaultSectionProperties() =>
        new(
            new PageSize { Width = 12240U, Height = 15840U },
            new PageMargin
            {
                Top = Style.MarginTwips(),
                Right = (uint)Style.MarginTwips(),
                Bottom = Style.MarginTwips(),
                Left = (uint)Style.MarginTwips(),
                Header = 720U,
                Footer = 720U,
                Gutter = 0U
            },
            new Columns { Space = "720" },
            new DocGrid { LinePitch = 360 });
}
