using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace RorexAutoResume.App;

[JsonConverter(typeof(JsonStringEnumConverter<AppThemeMode>))]
public enum AppThemeMode
{
    /// <summary>Follow the Windows "app mode" setting.</summary>
    System,
    Dark,
    Light
}

/// <summary>The app's own look. Unrelated to the resume appearance on the Customize tab.</summary>
public sealed record AppThemePreference
{
    public AppThemeMode Mode { get; init; } = AppThemeMode.System;
    public string Palette { get; init; } = AppThemePalette.DefaultId;
}

/// <summary>
/// A color theme. Accents are defined separately for dark and light mode so text
/// and borders keep enough contrast on either background.
/// </summary>
public sealed record AppThemePalette(
    string Id,
    string Name,
    string DarkAccent,
    string DarkAccentText,
    string DarkAccentDim,
    string LightAccent,
    string LightAccentText,
    string LightAccentDim,
    string? DarkPrimary = null,
    string? LightPrimary = null)
{
    public const string DefaultId = "paul-blue";

    public static IReadOnlyList<AppThemePalette> All { get; } =
    [
        new("paul-blue", "Paul Blue", "#2B88D8", "#9FD8FF", "#1F5F96", "#1A6FB5", "#0F548C", "#9CC3E6"),
        new("ocean", "Ocean Teal", "#14B8A6", "#5EEAD4", "#0E6B62", "#0D9488", "#0F766E", "#99D8D0"),
        new("emerald", "Emerald", "#10B981", "#6EE7B7", "#0B6B4C", "#059669", "#047857", "#9FD9C2"),
        new("violet", "Violet", "#8B5CF6", "#C4B5FD", "#4C3591", "#7C3AED", "#6D28D9", "#C9B6F5"),
        new("rose", "Rose", "#F43F5E", "#FDA4AF", "#8A2537", "#E11D48", "#BE123C", "#F3AFBD"),
        new("gold", "Classic Gold", "#D4AF37", "#F6E27A", "#806B24", "#B08A1E", "#7A5F0F", "#E2CD8A",
            DarkPrimary: "#2563EB", LightPrimary: "#2563EB"),
        new("graphite", "Graphite", "#94A3B8", "#E2E8F0", "#475569", "#475569", "#1E293B", "#B8C2D0")
    ];

    public static AppThemePalette Find(string? id) =>
        All.FirstOrDefault(palette => string.Equals(palette.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? All[0];

    public Color SwatchColor => Parse(LightAccent);

    internal static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);
}

/// <summary>
/// Applies the app theme by replacing the "Theme.*" brushes in a resource
/// dictionary. XAML refers to them with DynamicResource, so a change shows at
/// once without restarting the service or the browser workers.
/// </summary>
public static class AppTheme
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public static bool IsDark(AppThemeMode mode) => mode switch
    {
        AppThemeMode.Dark => true,
        AppThemeMode.Light => false,
        _ => !WindowsUsesLightApps()
    };

    public static void Apply(ResourceDictionary resources, AppThemePreference preference)
    {
        ArgumentNullException.ThrowIfNull(resources);
        var palette = AppThemePalette.Find(preference.Palette);
        var dark = IsDark(preference.Mode);
        foreach (var (key, color) in BuildColors(palette, dark))
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            resources[key] = brush;
        }

        // Built-in controls (ComboBox popups, text selection, menus) read these.
        resources[SystemColors.WindowBrushKey] = resources["Theme.Surface"];
        resources[SystemColors.WindowTextBrushKey] = resources["Theme.TextStrong"];
        resources[SystemColors.ControlBrushKey] = resources["Theme.Raised"];
        resources[SystemColors.ControlTextBrushKey] = resources["Theme.TextStrong"];
        resources[SystemColors.HighlightBrushKey] = resources["Theme.Selection"];
        resources[SystemColors.HighlightTextBrushKey] = resources["Theme.AccentText"];
        resources[SystemColors.InactiveSelectionHighlightBrushKey] = resources["Theme.Selection"];
        resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = resources["Theme.AccentText"];
    }

    public static IReadOnlyDictionary<string, Color> BuildColors(AppThemePalette palette, bool dark)
    {
        var accent = AppThemePalette.Parse(dark ? palette.DarkAccent : palette.LightAccent);
        var accentText = AppThemePalette.Parse(dark ? palette.DarkAccentText : palette.LightAccentText);
        var accentDim = AppThemePalette.Parse(dark ? palette.DarkAccentDim : palette.LightAccentDim);
        var primary = AppThemePalette.Parse(
            (dark ? palette.DarkPrimary : palette.LightPrimary) ?? (dark ? palette.DarkAccent : palette.LightAccent));

        // Primary buttons carry white text. Deepen bright accents until that text
        // reaches a 4.5:1 contrast ratio.
        for (var step = 0; step < 12 && ContrastRatio(Colors.White, primary) < 4.5; step++)
        {
            primary = Blend(primary, Colors.Black, .06);
        }

        // Neutrals take a faint tint of the accent so each theme has its own mood.
        Color Tint(string hex, double amount) => Blend(AppThemePalette.Parse(hex), accent, amount);
        var colors = dark
            ? new Dictionary<string, Color>
            {
                ["Theme.Window"] = Tint("#0A0F1A", .04),
                ["Theme.Panel"] = Tint("#101624", .05),
                ["Theme.Surface"] = Tint("#0D1322", .05),
                ["Theme.Raised"] = Tint("#161E2E", .06),
                ["Theme.RaisedHover"] = Tint("#1D2638", .08),
                ["Theme.RowAlt"] = Tint("#141B2A", .05),
                ["Theme.RowHover"] = Tint("#1F2A3D", .12),
                ["Theme.Border"] = Tint("#283246", .08),
                ["Theme.BorderStrong"] = Tint("#36425A", .10),
                ["Theme.GridLine"] = Tint("#222B3D", .06),
                ["Theme.Track"] = Tint("#252F44", .08),
                ["Theme.Button"] = Tint("#232E42", .10),
                ["Theme.ButtonHover"] = Tint("#2C3850", .16),
                ["Theme.Selection"] = Blend(AppThemePalette.Parse("#1C2536"), accent, .30),
                ["Theme.TextStrong"] = AppThemePalette.Parse("#F8FAFC"),
                ["Theme.Text"] = AppThemePalette.Parse("#E5E7EB"),
                ["Theme.TextSecondary"] = AppThemePalette.Parse("#CBD5E1"),
                ["Theme.TextMuted"] = AppThemePalette.Parse("#94A3B8"),
                ["Theme.TextFaint"] = AppThemePalette.Parse("#64748B"),
                ["Theme.Info"] = AppThemePalette.Parse("#60A5FA"),
                ["Theme.Success"] = AppThemePalette.Parse("#4ADE80"),
                ["Theme.SuccessText"] = AppThemePalette.Parse("#86EFAC"),
                ["Theme.SuccessBackground"] = AppThemePalette.Parse("#153A2A"),
                ["Theme.Danger"] = AppThemePalette.Parse("#F87171"),
                ["Theme.DangerText"] = AppThemePalette.Parse("#FCA5A5"),
                ["Theme.DangerBackground"] = AppThemePalette.Parse("#3F1D24")
            }
            : new Dictionary<string, Color>
            {
                ["Theme.Window"] = Tint("#EEF1F6", .04),
                ["Theme.Panel"] = Tint("#FFFFFF", .01),
                ["Theme.Surface"] = Tint("#FFFFFF", .00),
                ["Theme.Raised"] = Tint("#F4F6FA", .03),
                ["Theme.RaisedHover"] = Tint("#E9EDF4", .06),
                ["Theme.RowAlt"] = Tint("#F7F9FC", .02),
                ["Theme.RowHover"] = Tint("#EEF2F8", .10),
                ["Theme.Border"] = Tint("#D9DFE8", .06),
                ["Theme.BorderStrong"] = Tint("#BFC8D6", .08),
                ["Theme.GridLine"] = Tint("#E6EAF0", .04),
                ["Theme.Track"] = Tint("#E2E7EF", .06),
                ["Theme.Button"] = Tint("#EDF1F6", .06),
                ["Theme.ButtonHover"] = Tint("#E1E7F0", .12),
                ["Theme.Selection"] = Blend(AppThemePalette.Parse("#FFFFFF"), accent, .18),
                ["Theme.TextStrong"] = AppThemePalette.Parse("#0F172A"),
                ["Theme.Text"] = AppThemePalette.Parse("#1E293B"),
                ["Theme.TextSecondary"] = AppThemePalette.Parse("#334155"),
                ["Theme.TextMuted"] = AppThemePalette.Parse("#5B6678"),
                ["Theme.TextFaint"] = AppThemePalette.Parse("#7C8798"),
                ["Theme.Info"] = AppThemePalette.Parse("#2563EB"),
                ["Theme.Success"] = AppThemePalette.Parse("#16A34A"),
                ["Theme.SuccessText"] = AppThemePalette.Parse("#15803D"),
                ["Theme.SuccessBackground"] = AppThemePalette.Parse("#DCFCE7"),
                ["Theme.Danger"] = AppThemePalette.Parse("#DC2626"),
                ["Theme.DangerText"] = AppThemePalette.Parse("#B91C1C"),
                ["Theme.DangerBackground"] = AppThemePalette.Parse("#FEE2E2")
            };

        colors["Theme.Accent"] = accent;
        colors["Theme.AccentText"] = accentText;
        colors["Theme.AccentDim"] = accentDim;
        colors["Theme.Primary"] = primary;
        colors["Theme.PrimaryHover"] = dark ? Blend(primary, Colors.White, .14) : Blend(primary, Colors.Black, .12);
        colors["Theme.PrimaryBorder"] = dark ? Blend(primary, Colors.White, .22) : Blend(primary, Colors.Black, .18);
        colors["Theme.OnPrimary"] = Colors.White;
        return colors;
    }

    /// <summary>Gives the window a dark or light title bar (Windows 10 20H1 and later).</summary>
    public static void ApplyTitleBar(Window window, bool dark)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0)
        {
            return;
        }

        var value = dark ? 1 : 0;
        try
        {
            if (DwmSetWindowAttribute(handle, DwmUseImmersiveDarkMode, ref value, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(handle, DwmUseImmersiveDarkModeBefore20H1, ref value, sizeof(int));
            }
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    public static AppThemePreference Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var value = JsonSerializer.Deserialize<AppThemePreference>(File.ReadAllText(path), JsonOptions);
                if (value is not null)
                {
                    return value with { Palette = AppThemePalette.Find(value.Palette).Id };
                }
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            // A damaged preference file falls back to the default theme.
        }

        return new AppThemePreference();
    }

    public static void Save(string path, AppThemePreference preference)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(preference, JsonOptions));
        File.Move(temporary, path, overwrite: true);
    }

    private static bool WindowsUsesLightApps()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value != 0;
        }
        catch
        {
            return false;
        }
    }

    private static Color Blend(Color from, Color to, double amount)
    {
        byte Mix(byte a, byte b) => (byte)Math.Round(a + (b - a) * amount);
        return Color.FromRgb(Mix(from.R, to.R), Mix(from.G, to.G), Mix(from.B, to.B));
    }

    private static double RelativeLuminance(Color color)
    {
        static double Channel(byte value)
        {
            var c = value / 255.0;
            return c <= .03928 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4);
        }

        return .2126 * Channel(color.R) + .7152 * Channel(color.G) + .0722 * Channel(color.B);
    }

    public static double ContrastRatio(Color first, Color second)
    {
        var (a, b) = (RelativeLuminance(first), RelativeLuminance(second));
        return (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
    }

    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmUseImmersiveDarkModeBefore20H1 = 19;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
