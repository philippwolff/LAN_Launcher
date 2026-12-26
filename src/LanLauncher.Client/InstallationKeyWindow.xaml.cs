using System.IO;
using System.Windows;

namespace LanLauncher.Client;

internal partial class InstallationKeyWindow : Window, IDisposable
{
    private readonly string file;

    private InstallationKeyWindow(string root, string path, bool dark)
    {
        InitializeComponent();
        file = path;
        FileLabel.Text = Path.GetRelativePath(root, path);
        Left = Math.Max(SystemParameters.WorkArea.Left, SystemParameters.WorkArea.Right - Width - 12);
        Top = SystemParameters.WorkArea.Top + 12;
        Loaded += (_, _) => ThemeManager.Apply(dark);
        Closed += (_, _) => Contents.Clear();
    }

    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "key", "keys", "cdkey", "cdkeys", "serial", "serials", "productkey", "produktschlüssel"
    };

    internal static InstallationKeyWindow? Find(string root, bool dark)
    {
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
            var path = Directory.EnumerateFiles(root, "*.txt", options)
                .Where(p => Names.Contains(Path.GetFileNameWithoutExtension(p).Split(' ', '-', '_', '.').Last()))
                .OrderBy(p => Path.GetRelativePath(root, p).Count(c => c == Path.DirectorySeparatorChar))
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            return path == null ? null : new InstallationKeyWindow(root, path, dark);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (Contents.Visibility == Visibility.Visible)
        {
            Contents.Clear();
            Contents.Visibility = Visibility.Collapsed;
            Reveal.Content = "Datei anzeigen";
            return;
        }
        try
        {
            using var stream = File.OpenRead(file);
            if (stream.Length > 65536) throw new InvalidDataException();
            using var reader = new StreamReader(stream);
            Contents.Text = reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Contents.Text = "Die Textdatei ist nicht lesbar oder größer als 64 KB.";
        }
        Contents.Visibility = Visibility.Visible;
        Reveal.Content = "Ausblenden";
    }

    public void Dispose()
    {
        if (IsLoaded) Close();
    }
}
