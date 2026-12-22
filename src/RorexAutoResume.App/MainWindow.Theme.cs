using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace RorexAutoResume.App;

/// <summary>Dark/light mode and color themes for the app window.</summary>
public partial class MainWindow
{
    private string _themePreferencePath = string.Empty;
    private AppThemePreference _themePreference = new();
    private bool _updatingThemeControls;

    private void InitializeTheme()
    {
        _themePreferencePath = Path.Combine(_bootstrapDataDirectory, "ui-theme.json");
        _themePreference = AppTheme.Load(_themePreferencePath);
        HeaderPaletteCombo.ItemsSource = AppThemePalette.All;
        ThemePaletteList.ItemsSource = AppThemePalette.All;
        ApplyTheme(_themePreference, save: false);
        SourceInitialized += (_, _) => AppTheme.ApplyTitleBar(this, AppTheme.IsDark(_themePreference.Mode));
        SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
        Closed += (_, _) => SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;
    }

    private void ApplyTheme(AppThemePreference preference, bool save)
    {
        _themePreference = preference with { Palette = AppThemePalette.Find(preference.Palette).Id };
        AppTheme.Apply(Resources, _themePreference);
        var dark = AppTheme.IsDark(_themePreference.Mode);
        AppTheme.ApplyTitleBar(this, dark);
        UpdateThemeControls(dark);
        if (!save)
        {
            return;
        }

        try
        {
            AppTheme.Save(_themePreferencePath, _themePreference);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SetStatus($"The theme was applied but could not be saved: {exception.Message}");
        }
    }

    private void UpdateThemeControls(bool dark)
    {
        _updatingThemeControls = true;
        try
        {
            var palette = AppThemePalette.Find(_themePreference.Palette);
            HeaderPaletteCombo.SelectedItem = palette;
            ThemePaletteList.SelectedItem = palette;
            ThemeModeCombo.SelectedItem = ThemeModeCombo.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => item.Tag as string == _themePreference.Mode.ToString());
            // Segoe MDL2 Assets ships with Windows 10 and later: E706 = sun, E708 = moon.
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(new TextBlock
            {
                Text = dark ? "\uE706" : "\uE708",
                FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 14,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            content.Children.Add(new TextBlock
            {
                Text = dark ? "Light mode" : "Dark mode",
                VerticalAlignment = VerticalAlignment.Center
            });
            ThemeModeButton.Content = content;
        }
        finally
        {
            _updatingThemeControls = false;
        }
    }

    private void ThemeModeButton_Click(object sender, RoutedEventArgs e)
    {
        var mode = AppTheme.IsDark(_themePreference.Mode) ? AppThemeMode.Light : AppThemeMode.Dark;
        ApplyTheme(_themePreference with { Mode = mode }, save: true);
    }

    private void ThemeModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingThemeControls ||
            (ThemeModeCombo.SelectedItem as ComboBoxItem)?.Tag is not string tag ||
            !Enum.TryParse<AppThemeMode>(tag, out var mode))
        {
            return;
        }

        ApplyTheme(_themePreference with { Mode = mode }, save: true);
    }

    private void HeaderPaletteCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        SelectPalette(HeaderPaletteCombo.SelectedItem as AppThemePalette);

    private void ThemePaletteList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        SelectPalette(ThemePaletteList.SelectedItem as AppThemePalette);

    private void SelectPalette(AppThemePalette? palette)
    {
        if (_updatingThemeControls || palette is null || palette.Id == _themePreference.Palette)
        {
            return;
        }

        ApplyTheme(_themePreference with { Palette = palette.Id }, save: true);
    }

    private void SystemEvents_UserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General && _themePreference.Mode == AppThemeMode.System)
        {
            Dispatcher.BeginInvoke(() => ApplyTheme(_themePreference, save: false));
        }
    }

    /// <summary>Points a property at a theme brush so it follows later theme changes.</summary>
    private static void SetThemeBrush(FrameworkElement element, DependencyProperty property, string key) =>
        element.SetResourceReference(property, key);
}
