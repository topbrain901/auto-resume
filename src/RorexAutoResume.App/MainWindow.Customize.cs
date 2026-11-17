using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using RorexAutoResume.Core.Models;
using RorexAutoResume.Infrastructure.Artifacts;
using RorexAutoResume.Infrastructure.Persistence;

namespace RorexAutoResume.App;

public partial class MainWindow
{
    private static readonly JsonSerializerOptions PreviewJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private WebView2? _customizePreview;
    private CoreWebView2Environment? _customizePreviewEnvironment;
    private int _customizePreviewGeneration;
    private string? _previewDocxPath;
    private bool _loadingCustomizeAppearance;

    private void LoadResumeFonts()
    {
        if (CustomizeFontCombo.Items.Count > 0)
        {
            return;
        }

        var fonts = Fonts.SystemFontFamilies
            .Select(font => font.Source)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase);
        foreach (var font in fonts)
        {
            CustomizeFontCombo.Items.Add(font);
        }

        SelectFont(ResumeAppearance.DefaultFontFamily);
    }

    private void RestoreCustomizeCandidate(string? normalizedName)
    {
        var match = _candidateProjects.FirstOrDefault(row =>
            CandidateProjectRouting.NormalizeLegalName(row.LegalName)
                .Equals(normalizedName, StringComparison.Ordinal));
        CustomizeCandidateCombo.SelectedItem = match ?? _candidateProjects.FirstOrDefault();
        if (CustomizeCandidateCombo.SelectedItem is null)
        {
            ApplyAppearance(ResumeAppearance.Default);
        }
    }

    private void CustomizeCandidateCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingCustomizeAppearance)
        {
            return;
        }

        if (CustomizeCandidateCombo.SelectedItem is CandidateProjectRowViewModel row)
        {
            ApplyAppearance(row.Appearance.Normalize());
        }
    }

    private void CustomizeColor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is not TextBox box)
        {
            return;
        }

        var swatch = ReferenceEquals(box, CustomizeAccentColorTextBox) ? CustomizeAccentSwatch
            : ReferenceEquals(box, CustomizeTextColorTextBox) ? CustomizeTextSwatch
            : ReferenceEquals(box, CustomizeMutedColorTextBox) ? CustomizeMutedSwatch
            : null;
        if (swatch is null)
        {
            return;
        }

        try
        {
            var hex = ReadColor(box.Text, "Color");
            swatch.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + hex));
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            swatch.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#334155"));
        }
    }

    private async void SaveAppearance_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            CustomizeSaveButton.IsEnabled = false;
            var row = CustomizeCandidateCombo.SelectedItem as CandidateProjectRowViewModel
                ?? throw new InvalidOperationException("Choose a candidate.");
            if (string.IsNullOrWhiteSpace(row.LegalName))
            {
                throw new InvalidOperationException(
                    "Enter this candidate's Legal Name in Settings before saving a style.");
            }

            if (_settings is null || _settingsStore is null)
            {
                throw new InvalidOperationException("Settings have not loaded.");
            }

            var appearance = ReadAppearance();
            var normalizedName = CandidateProjectRouting.NormalizeLegalName(row.LegalName);
            var projects = _settings.CandidateProjects.ToArray();
            var index = Array.FindIndex(
                projects,
                project => CandidateProjectRouting.NormalizeLegalName(project.LegalName)
                    .Equals(normalizedName, StringComparison.Ordinal));
            if (index < 0)
            {
                throw new InvalidOperationException(
                    "Save Settings first so this candidate is stored. Then save the style.");
            }

            projects[index] = projects[index] with { Appearance = appearance };
            var updated = _settings with { CandidateProjects = projects };
            await _settingsStore.SaveAsync(updated, _lifetime.Token);
            _settings = updated;
            row.Appearance = appearance;
            ApplyAppearance(appearance);
            SetCustomizeStatus($"Saved for {row.LegalName.Trim()}. New resumes for this candidate use this style.");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            SetCustomizeStatus(exception.Message, error: true);
        }
        finally
        {
            if (!_isClosing)
            {
                CustomizeSaveButton.IsEnabled = true;
            }
        }
    }

    private void ResetAppearance_Click(object sender, RoutedEventArgs e)
    {
        ApplyAppearance(ResumeAppearance.Default);
        SetCustomizeStatus("Restored the original template values. Save style to keep them for this candidate.");
    }

    private async void PreviewTemplate_Click(object sender, RoutedEventArgs e)
    {
        await RunPreviewAsync(() => ShowResumePreviewAsync(CreateTemplateSample(), "template"));
    }

    private async void PreviewJson_Click(object sender, RoutedEventArgs e)
    {
        await RunPreviewAsync(() =>
        {
            if (!_manualResumeParser.TryParse(CustomizeJsonTextBox.Text, out var resume, out var error) ||
                resume is null)
            {
                throw new FormatException(error ?? "The JSON is not a valid resume.");
            }

            return ShowResumePreviewAsync(resume, "json");
        });
    }

    private void InsertSampleJson_Click(object sender, RoutedEventArgs e)
    {
        CustomizeJsonTextBox.Text = JsonSerializer.Serialize(CreateTemplateSample(), PreviewJsonOptions);
        SetCustomizeStatus("Sample resume JSON inserted. Preview from JSON to see it in this style.");
    }

    private void OpenPreviewDocx_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_previewDocxPath) || !File.Exists(_previewDocxPath))
        {
            SetCustomizeStatus("Preview a template or JSON resume first.", error: true);
            return;
        }

        Process.Start(new ProcessStartInfo(_previewDocxPath) { UseShellExecute = true });
    }

    private async Task RunPreviewAsync(Func<Task> action)
    {
        try
        {
            SetPreviewBusy(true);
            await action();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            SetCustomizeStatus(exception.Message, error: true);
        }
        finally
        {
            if (!_isClosing)
            {
                SetPreviewBusy(false);
            }
        }
    }

    private async Task ShowResumePreviewAsync(ResumeDocument resume, string kind)
    {
        var generation = Interlocked.Increment(ref _customizePreviewGeneration);
        var appearance = ReadAppearance();
        var directory = Path.Combine(_bootstrapDataDirectory, "previews");
        Directory.CreateDirectory(directory);
        var docxPath = Path.Combine(directory, $"{kind}-{generation}.docx");
        var pdfPath = Path.Combine(directory, $"{kind}-{generation}.pdf");
        SetCustomizeStatus(kind == "template"
            ? "Rendering the template DOCX…"
            : "Rendering the resume DOCX…");
        await new OpenXmlResumeDocxRenderer().RenderAsync(resume, docxPath, _lifetime.Token, appearance);
        if (generation != _customizePreviewGeneration || _isClosing)
        {
            return;
        }

        _previewDocxPath = docxPath;
        CustomizeOpenDocxButton.IsEnabled = true;
        await EnsureCustomizePreviewAsync();
        if (generation != _customizePreviewGeneration || _isClosing || _customizePreview?.CoreWebView2 is null)
        {
            return;
        }

        _customizePreview.CoreWebView2.NavigateToString(ResumeHtmlRenderer.Render(resume, appearance));
        CustomizePreviewCaption.Text = kind == "template" ? "TEMPLATE PREVIEW" : "JSON RESUME PREVIEW";
        SetCustomizeStatus("Converting the DOCX so the preview matches Word…");
        try
        {
            var converter = new LayeredPdfConverter(
            [
                new WordComPdfConverter(),
                new LibreOfficePdfConverter(NullIfWhiteSpace(_settings?.LibreOfficeExecutablePath ?? string.Empty))
            ]);
            await converter.ConvertAsync(
                new PdfConversionRequest(resume, docxPath, pdfPath, appearance),
                _lifetime.Token);
            if (generation != _customizePreviewGeneration || _isClosing || _customizePreview.CoreWebView2 is null)
            {
                return;
            }

            _customizePreview.CoreWebView2.Navigate(new Uri(pdfPath).AbsoluteUri);
            DeleteOldPreviews(directory, docxPath, pdfPath);
            SetCustomizeStatus($"Showing the DOCX as a PDF. Open DOCX to inspect the Word file: {docxPath}");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (generation != _customizePreviewGeneration || _isClosing)
            {
                return;
            }

            DeleteOldPreviews(directory, docxPath, null);
            SetCustomizeStatus(
                "Showing a layout preview. Open DOCX for the Word file. " +
                $"PDF conversion was unavailable: {exception.Message}");
        }
    }

    private async Task EnsureCustomizePreviewAsync()
    {
        if (_customizePreview?.CoreWebView2 is not null)
        {
            return;
        }

        _customizePreviewEnvironment ??= await CoreWebView2Environment.CreateAsync(
            browserExecutableFolder: null,
            userDataFolder: Path.Combine(_bootstrapDataDirectory, "WebView2-Preview"));
        var view = new WebView2
        {
            DefaultBackgroundColor = System.Drawing.Color.White
        };
        CustomizePreviewHost.Children.Clear();
        CustomizePreviewHost.Children.Add(view);
        await view.EnsureCoreWebView2Async(_customizePreviewEnvironment);
        view.CoreWebView2.Settings.AreDevToolsEnabled = false;
        view.CoreWebView2.Settings.IsStatusBarEnabled = false;
        _customizePreview = view;
    }

    private void DisposeCustomizePreview()
    {
        if (_customizePreview is null)
        {
            return;
        }

        CustomizePreviewHost.Children.Clear();
        _customizePreview.Dispose();
        _customizePreview = null;
    }

    private ResumeDocument CreateTemplateSample()
    {
        var candidate = (CustomizeCandidateCombo.SelectedItem as CandidateProjectRowViewModel)?.LegalName.Trim();
        var name = string.IsNullOrWhiteSpace(candidate) ? "Alex Morgan" : candidate;
        return new ResumeDocument
        {
            Name = name,
            Contact = "alex.morgan@example.com | (555) 010-2000 | Austin, TX",
            Title = "Senior Software Engineer",
            Summary =
            [
                "Software engineer who builds reliable services and clear product experiences. This preview shows the font, sizes, colors, and spacing for this candidate."
            ],
            CoreSkills =
            [
                new ResumeSkillGroup { Category = "Languages", Items = "C#, TypeScript, SQL" },
                new ResumeSkillGroup { Category = "Platforms", Items = "**Azure**, Docker, PostgreSQL" }
            ],
            Experience =
            [
                new ResumeExperience
                {
                    Role = "Senior Software Engineer",
                    DisplayRole = "Senior Software Engineer",
                    Company = "Northwind Labs",
                    Location = "Austin, TX",
                    Dates = "2021 — Present",
                    RoleDescription = "Leads delivery of customer-facing services.",
                    Technologies = "C#, Azure, PostgreSQL",
                    Bullets =
                    [
                        "Shipped a billing platform that **cut invoice time by 30%**.",
                        "Mentored four engineers and kept the release train on schedule."
                    ]
                }
            ],
            Education =
            [
                new ResumeEducation
                {
                    Degree = "B.S. Computer Science",
                    School = "State University",
                    Location = "Austin, TX",
                    Dates = "2017"
                }
            ]
        };
    }

    private void ApplyAppearance(ResumeAppearance appearance)
    {
        var style = appearance.Normalize();
        SelectFont(style.FontFamily);
        CustomizeBodySizeTextBox.Text = style.BodySizePoints.ToString("0.##", CultureInfo.CurrentCulture);
        CustomizeNameSizeTextBox.Text = style.NameSizePoints.ToString("0.##", CultureInfo.CurrentCulture);
        CustomizeHeadingSizeTextBox.Text = style.HeadingSizePoints.ToString("0.##", CultureInfo.CurrentCulture);
        CustomizeRoleSizeTextBox.Text = style.RoleSizePoints.ToString("0.##", CultureInfo.CurrentCulture);
        CustomizeAccentColorTextBox.Text = "#" + style.AccentColor;
        CustomizeTextColorTextBox.Text = "#" + style.TextColor;
        CustomizeMutedColorTextBox.Text = "#" + style.MutedColor;
        CustomizeMarginTextBox.Text = style.MarginInches.ToString("0.##", CultureInfo.CurrentCulture);
        CustomizeLineSpacingTextBox.Text = style.LineSpacing.ToString("0.##", CultureInfo.CurrentCulture);
        CustomizeSectionSpacingTextBox.Text = style.SectionSpacing.ToString("0.##", CultureInfo.CurrentCulture);
        CustomizeHeaderAlignmentCombo.SelectedIndex = style.IsLeftAligned() ? 1 : 0;
        CustomizeUppercaseCheckBox.IsChecked = style.UppercaseHeadings;
        CustomizeHeadingUnderlineCheckBox.IsChecked = style.HeadingUnderline;
        CustomizeBoldNameCheckBox.IsChecked = style.BoldName;
    }

    private ResumeAppearance ReadAppearance()
    {
        var font = (CustomizeFontCombo.SelectedItem as string)?.Trim() ?? string.Empty;
        if (font.Length == 0)
        {
            throw new ArgumentException("Choose a font.");
        }

        var appearance = new ResumeAppearance
        {
            FontFamily = font,
            BodySizePoints = ReadDouble(CustomizeBodySizeTextBox.Text, "Body size", 8, 14),
            NameSizePoints = ReadDouble(CustomizeNameSizeTextBox.Text, "Name size", 12, 28),
            HeadingSizePoints = ReadDouble(CustomizeHeadingSizeTextBox.Text, "Heading size", 9, 18),
            RoleSizePoints = ReadDouble(CustomizeRoleSizeTextBox.Text, "Role size", 8, 16),
            AccentColor = ReadColor(CustomizeAccentColorTextBox.Text, "Accent color"),
            TextColor = ReadColor(CustomizeTextColorTextBox.Text, "Text color"),
            MutedColor = ReadColor(CustomizeMutedColorTextBox.Text, "Muted color"),
            MarginInches = ReadDouble(CustomizeMarginTextBox.Text, "Margin", 0.4, 1.25),
            LineSpacing = ReadDouble(CustomizeLineSpacingTextBox.Text, "Line spacing", 0.9, 1.5),
            SectionSpacing = ReadDouble(CustomizeSectionSpacingTextBox.Text, "Section spacing", 0.6, 1.6),
            HeaderAlignment = (CustomizeHeaderAlignmentCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Center",
            UppercaseHeadings = CustomizeUppercaseCheckBox.IsChecked == true,
            HeadingUnderline = CustomizeHeadingUnderlineCheckBox.IsChecked == true,
            BoldName = CustomizeBoldNameCheckBox.IsChecked == true
        }.Normalize();
        if (!appearance.FontFamily.Equals(font, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Choose a font from the list.");
        }

        return appearance;
    }

    private void SelectFont(string font)
    {
        var match = CustomizeFontCombo.Items
            .Cast<object>()
            .Select(item => item as string)
            .FirstOrDefault(item => item is not null && item.Equals(font, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            CustomizeFontCombo.Items.Add(font);
            CustomizeFontCombo.SelectedItem = font;
            return;
        }

        CustomizeFontCombo.SelectedItem = match;
    }

    private static double ReadDouble(string text, string label, double minimum, double maximum)
    {
        var trimmed = text.Trim();
        if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) &&
            !double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            throw new ArgumentException($"{label} must be a number.");
        }

        if (value < minimum || value > maximum)
        {
            throw new ArgumentException($"{label} must be between {minimum} and {maximum}.");
        }

        return value;
    }

    private static string ReadColor(string text, string label)
    {
        var hex = text.Trim().TrimStart('#');
        if (hex.Length == 3 && hex.All(Uri.IsHexDigit))
        {
            hex = string.Concat(hex.Select(character => $"{character}{character}"));
        }

        if (hex.Length != 6 || !hex.All(Uri.IsHexDigit))
        {
            throw new ArgumentException($"{label} must be a hex color such as #168FFF.");
        }

        return hex.ToUpperInvariant();
    }

    private void SetPreviewBusy(bool busy)
    {
        CustomizePreviewTemplateButton.IsEnabled = !busy;
        CustomizePreviewJsonButton.IsEnabled = !busy;
        CustomizeSaveButton.IsEnabled = !busy;
        CustomizeResetButton.IsEnabled = !busy;
        CustomizeInsertSampleButton.IsEnabled = !busy;
    }

    private void SetCustomizeStatus(string message, bool error = false)
    {
        CustomizeResultText.Foreground = new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(error ? "#FCA5A5" : "#94A3B8"));
        CustomizeResultText.Text = message;
    }

    private static void DeleteOldPreviews(string directory, string keepDocx, string? keepPdf)
    {
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            if (string.Equals(file, keepDocx, StringComparison.OrdinalIgnoreCase) ||
                (keepPdf is not null && string.Equals(file, keepPdf, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
