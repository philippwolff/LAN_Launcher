using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LanLauncher.Client;

internal static class ThemeManager
{
    internal static void Apply(bool dark)
    {
        var background = Brush(dark ? "#252830" : "#C0C0C0");
        var input = Brush(dark ? "#343945" : "#FFFFFF");
        var foreground = Brush(dark ? "#F2F3F6" : "#000000");
        var border = Brush(dark ? "#5A6270" : "#808080");
        var selection = Brush(dark ? "#45567C" : "#D6E8FF");

        foreach (Window window in Application.Current.Windows)
        {
            window.Background = background;
            window.Foreground = foreground;
            ApplyChildren(window, dark, background, input, foreground, border, selection);
        }
    }

    private static SolidColorBrush Brush(string hex) => new((Color)ColorConverter.ConvertFromString(hex));

    private static bool UsesLightDropdown(ComboBox combo) =>
        combo.Name is "PlayerFilter" or "GenreFilter" or "UploadBaseGameBox" or "InboxFiles" ||
        Window.GetWindow(combo) is ModSettingsWindow;

    private static bool IsGameFilterChild(DependencyObject element)
    {
        for (var parent = VisualTreeHelper.GetParent(element); parent is not null;
             parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is ComboBox combo &&
                UsesLightDropdown(combo))
                return true;
        }
        return false;
    }

    private static void ApplyChildren(DependencyObject parent, bool dark, Brush background,
        Brush input, Brush foreground, Brush border, Brush selection)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Control control)
            {
                if (control is TextBox or PasswordBox or ListBox or ComboBox)
                    control.Background = input;
                else if (control is Button or GroupBox or CheckBox or Expander)
                    control.Background = background;
                if (control is ListBox { Name: "GamesList" } library)
                {
                    library.Foreground = foreground;
                    library.BorderBrush = border;
                    library.Resources["LibraryHover"] = selection;
                    library.Resources["LibraryAvailable"] = dark ? Brush("#354763") : Brush("#A9CFFF");
                    // Let the item template handle state changes and recycled rows.
                    continue;
                }
                if (control is ListBox installerList && installerList.Name == "InstallersList")
                {
                    installerList.Foreground = dark ? Brushes.White : Brushes.Black;
                    installerList.BorderBrush = border;
                    installerList.Resources[SystemColors.ControlBrushKey] = background;
                    installerList.Resources["InstallerHover"] = selection;
                    installerList.Resources["InstallerEdge"] = dark ? border : installerList.FindResource("Win98Highlight");
                    // Local values on generated rows or text would override selection and hover.
                    continue;
                }
                if (control is ComboBox combo && UsesLightDropdown(combo))
                {
                    // Native dropdowns keep their light native background even in dark mode.
                    // Force dark text on both the selection and generated dropdown items.
                    combo.Background = Brush("#FFFFFF");
                    combo.Foreground = Brush("#000000");
                    combo.ItemContainerStyle = new Style(typeof(ComboBoxItem))
                    {
                        Setters =
                        {
                            new Setter(Control.ForegroundProperty, Brush("#000000")),
                            new Setter(Control.BackgroundProperty, Brush("#FFFFFF"))
                        }
                    };
                }
                else if (control is not ListBoxItem)
                    control.Foreground = foreground;
                if (control is Button or TextBox or PasswordBox or ListBox or ComboBox or GroupBox)
                    control.BorderBrush = border;
                if (control is ListBoxItem item)
                {
                    item.Background = item.IsSelected ? selection : input;
                    item.Foreground = foreground;
                }
            }
            else if (child is TextBlock filterText && IsGameFilterChild(filterText))
            {
                // The selected ComboBox item is rendered by a TextBlock inside its template.
                // Keep that text black even after theme changes and template regeneration.
                filterText.Foreground = Brush("#000000");
            }
            else if (child is TextBlock text && !text.Name.Equals("LauncherVersionText", StringComparison.Ordinal))
            {
                // Preserve explicit white text in the blue header, but adapt ordinary text.
                if (text.Foreground is SolidColorBrush brush &&
                    brush.Color == Colors.Black)
                    text.Foreground = foreground;
            }
            ApplyChildren(child, dark, background, input, foreground, border, selection);
        }
    }
}
