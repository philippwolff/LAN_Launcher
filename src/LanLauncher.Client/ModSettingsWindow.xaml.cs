using System.Windows;
using LanLauncher.Shared;

namespace LanLauncher.Client;

public partial class ModSettingsWindow : Window
{
    public ModConfiguration? Configuration { get; private set; }

    public ModSettingsWindow(GameInfo[] games, ModConfiguration? existing, string? preferredBaseGameId = null)
    {
        InitializeComponent();
        Loaded += (_, _) => ThemeManager.Apply(LauncherSettings.Load().DarkMode);
        BaseGameBox.ItemsSource = games;
        BaseGameBox.SelectedItem = games.FirstOrDefault(g => g.Id == (preferredBaseGameId ?? existing?.BaseGameId));
        if (existing is not null)
        {
            TargetBox.SelectedIndex = existing.Target switch { "Documents" => 1, "Custom" => 2, _ => 0 };
            TargetPathBox.Text = existing.TargetPath;
            InstallBox.SelectedIndex = existing.InstallMode == "Zip" ? 1 : 0;
            LaunchBox.SelectedIndex = existing.LaunchMode switch { "Base" => 1, "Manual" => 2, _ => 0 };
            FilesBox.Text = string.Join(Environment.NewLine, existing.ActivationFiles ?? []);
            ActivationBox.Text = existing.ActivationPath;
            LauncherBox.Text = existing.LauncherExe;
            StepsBox.Text = string.Join(Environment.NewLine, existing.InstallerSteps);
        }
        void UpdateFields()
        {
            StepsPanel.IsEnabled = InstallBox.SelectedIndex == 0;
            LauncherBox.IsEnabled = LaunchBox.SelectedIndex == 0;
            ActivationPanel.IsEnabled = LaunchBox.SelectedIndex != 2;
        }
        InstallBox.SelectionChanged += (_, _) => UpdateFields();
        LaunchBox.SelectionChanged += (_, _) => UpdateFields();
        UpdateFields();
    }

    private void Help_Click(object sender, RoutedEventArgs e)
    {
        new ModHelpWindow { Owner = this }.ShowDialog();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (BaseGameBox.SelectedItem is not GameInfo game)
        {
            MessageBox.Show(this, "Bitte Hauptspiel auswählen.");
            return;
        }
        static string[] Lines(string text) => text.Split(['\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Configuration = new ModConfiguration(game.Id, LauncherBox.IsEnabled ? LauncherBox.Text.Trim() : "",
            StepsPanel.IsEnabled ? Lines(StepsBox.Text) : [],
            TargetBox.SelectedIndex switch { 1 => "Documents", 2 => "Custom", _ => "Game" },
            TargetPathBox.Text.Trim(), StepsPanel.IsEnabled ? "Installer" : "Zip",
            LaunchBox.SelectedIndex switch { 1 => "Base", 2 => "Manual", _ => "Own" },
            ActivationPanel.IsEnabled ? Lines(FilesBox.Text) : [], ActivationBox.Text.Trim());
        try { Configuration.Validate(); }
        catch (ArgumentException ex) { MessageBox.Show(this, ex.Message); return; }
        DialogResult = true;
    }
}
