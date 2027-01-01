using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace LanLauncher.Client;

public partial class InstallerOrderWindow : Window
{
    private sealed record InstallerEntry(string Path, string Display);
    private readonly ObservableCollection<InstallerEntry> entries = new();
    private readonly string extractionFolder;
    public string[] OrderedInstallers => entries.Select(x => x.Path).ToArray();

    public InstallerOrderWindow(string extractionFolder, IEnumerable<string> installers)
    {
        this.extractionFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(extractionFolder));
        InitializeComponent();
        foreach (var path in installers)
        {
            var fullPath = Path.GetFullPath(path);
            entries.Add(new InstallerEntry(fullPath, Path.GetRelativePath(this.extractionFolder, fullPath)));
        }
        InstallersList.ItemsSource = entries;
        if (entries.Count > 0) InstallersList.SelectedIndex = 0;
        UpdateOrderButtons();
    }

    private void Window_Loaded(object sender, RoutedEventArgs e) =>
        ThemeManager.Apply(LauncherSettings.Load().DarkMode);

    private void InstallersList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdateOrderButtons();

    private void UpdateOrderButtons()
    {
        UpButton.IsEnabled = InstallersList.SelectedIndex > 0;
        DownButton.IsEnabled = InstallersList.SelectedIndex >= 0 &&
                               InstallersList.SelectedIndex < entries.Count - 1;
        RemoveButton.IsEnabled = InstallersList.SelectedIndex >= 0 && entries.Count > 1;
    }

    private void AddExe_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "Weitere Installationsprogramme aus dem Spielpaket auswählen",
            InitialDirectory = extractionFolder,
            Filter = "Anwendungen (*.exe)|*.exe",
            Multiselect = true,
            CheckFileExists = true,
            CheckPathExists = true,
            DereferenceLinks = false
        };
        if (picker.ShowDialog(this) != true) return;

        var skipped = new List<string>();
        foreach (var path in picker.FileNames)
            if (!TryAddInstaller(path, out var reason))
                skipped.Add(Path.GetFileName(path) + ": " + reason);

        if (skipped.Count > 0)
            MessageBox.Show(this, string.Join("\n", skipped), "EXE nicht hinzugefügt",
                MessageBoxButton.OK, MessageBoxImage.Information);
    }

    internal bool TryAddInstaller(string path, out string reason)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            var relativePath = Path.GetRelativePath(extractionFolder, fullPath);
            if (Path.IsPathRooted(relativePath) || relativePath == ".." ||
                relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                reason = "Nur Dateien aus dem entpackten Spielpaket sind zulässig.";
                return false;
            }
            if (!string.Equals(Path.GetExtension(fullPath), ".exe", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(fullPath))
            {
                reason = "Bitte eine vorhandene EXE-Datei auswählen.";
                return false;
            }
            // Do not allow a link inside the package to redirect to a file outside it.
            var component = fullPath;
            while (!string.Equals(component, extractionFolder, StringComparison.OrdinalIgnoreCase))
            {
                if ((File.GetAttributes(component) & FileAttributes.ReparsePoint) != 0)
                {
                    reason = "Verknüpfungen und umgeleitete Ordner sind nicht zulässig.";
                    return false;
                }
                var parent = Path.GetDirectoryName(component);
                if (parent == null)
                {
                    reason = "Die Datei liegt nicht im entpackten Spielpaket.";
                    return false;
                }
                component = parent;
            }
            if (entries.Any(x => string.Equals(x.Path, fullPath, StringComparison.OrdinalIgnoreCase)))
            {
                reason = "Bereits in der Installationsreihenfolge enthalten.";
                return false;
            }

            var entry = new InstallerEntry(fullPath, relativePath);
            entries.Add(entry);
            InstallersList.SelectedItem = entry;
            InstallersList.ScrollIntoView(entry);
            UpdateOrderButtons();
            reason = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            reason = "Datei konnte nicht geprüft werden.";
            return false;
        }
    }

    private void Move(int offset)
    {
        var index = InstallersList.SelectedIndex;
        var next = index + offset;
        if (index < 0 || next < 0 || next >= entries.Count) return;
        entries.Move(index, next);
        InstallersList.SelectedIndex = next;
        InstallersList.ScrollIntoView(entries[next]);
        UpdateOrderButtons();
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        var index = InstallersList.SelectedIndex;
        if (index < 0 || entries.Count <= 1) return;
        entries.RemoveAt(index);
        InstallersList.SelectedIndex = Math.Min(index, entries.Count - 1);
        UpdateOrderButtons();
    }

    private void Up_Click(object sender, RoutedEventArgs e) => Move(-1);
    private void Down_Click(object sender, RoutedEventArgs e) => Move(1);
    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
