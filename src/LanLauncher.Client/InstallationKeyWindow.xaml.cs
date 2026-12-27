using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LanLauncher.Shared;

namespace LanLauncher.Client;

internal partial class InstallationKeyWindow : Window, IDisposable
{
    private readonly string file;
    internal Func<string?, Task<KeyUsageResponse>>? SyncUsage { get; set; }
    internal sealed record Entry(string Line, string Fingerprint, bool Used = false, bool CanMark = false)
    {
        public override string ToString() => "Produktschlüssel";
    }
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool syncing;
    private int generation;

    private InstallationKeyWindow(string root, string path, bool dark)
    {
        InitializeComponent();
        file = path;
        FileLabel.Text = Path.GetRelativePath(root, path);
        Left = Math.Max(SystemParameters.WorkArea.Left, SystemParameters.WorkArea.Right - Width - 12);
        Top = SystemParameters.WorkArea.Top + 12;
        Loaded += (_, _) => ThemeManager.Apply(dark);
        timer.Tick += async (_, _) => await RefreshUsageAsync();
        Closed += (_, _) => HideDetails();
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

    private void HideDetails()
    {
        generation++;
        timer.Stop();
        Contents.ItemsSource = null;
        Details.Visibility = Visibility.Collapsed;
        Reveal.Content = "Datei anzeigen";
    }

    private async void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (Details.Visibility == Visibility.Visible)
        {
            HideDetails();
            return;
        }
        Details.Visibility = Visibility.Visible;
        Reveal.Content = "Ausblenden";
        try
        {
            using var stream = File.OpenRead(file);
            if (stream.Length > 65536) throw new InvalidDataException();
            using var reader = new StreamReader(stream);
            Contents.ItemsSource = reader.ReadToEnd().Split(['\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => new Entry(line, Convert.ToHexString(SHA256.HashData(
                    Encoding.UTF8.GetBytes(string.Concat(line.Where(c => !char.IsWhiteSpace(c) && c != '-')).ToUpperInvariant())))))
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            UsageStatus.Text = "Die Textdatei ist nicht lesbar oder größer als 64 KB.";
            return;
        }
        if (SyncUsage == null)
        {
            UsageStatus.Text = "Offline – Nutzungsstatus unbekannt. Markieren ist deaktiviert.";
            return;
        }
        UsageStatus.Text = "Nutzungsstatus wird geladen …";
        timer.Start();
        await RefreshUsageAsync();
    }

    private async void Mark_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: Entry entry } box) return;
        box.IsChecked = entry.Used;
        if (!entry.CanMark || syncing) return;
        timer.Stop();
        if (MessageBox.Show(this, "Diesen Schlüssel für alle Spieler dauerhaft als genutzt markieren?",
            "Nutzung bestätigen", MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No) == MessageBoxResult.Yes)
            await RefreshUsageAsync(entry.Fingerprint);
        if (IsLoaded && Details.IsVisible) timer.Start();
    }

    internal async Task RefreshUsageAsync(string? mark = null)
    {
        if (syncing || SyncUsage == null || Contents.ItemsSource is not Entry[] rows) return;
        var current = generation;
        syncing = true;
        if (mark != null) UsageStatus.Text = "Markierung wird gespeichert …";
        try
        {
            var response = await SyncUsage(mark);
            if (generation != current) return;
            var used = response.Used.ToHashSet(StringComparer.Ordinal);
            var updated = rows.Select(row => row with
                { Used = used.Contains(row.Fingerprint), CanMark = !used.Contains(row.Fingerprint) }).ToArray();
            if (!rows.SequenceEqual(updated)) Contents.ItemsSource = updated;
            UsageStatus.Text = response.AlreadyUsed ? "Dieser Schlüssel war bereits als genutzt markiert."
                : mark != null ? "Auf dem Server als genutzt gespeichert."
                : "Haken gelten für alle Spieler. Aktualisierung alle 5 Sekunden.";
        }
        catch (Exception)
        {
            if (generation != current) return;
            Contents.ItemsSource = rows.Select(row => row with { CanMark = false }).ToArray();
            UsageStatus.Text = "Serverstatus unbestätigt. Verbindung und Serverversion prüfen. Erneuter Abruf folgt.";
        }
        finally { syncing = false; }
    }

    public void Dispose()
    {
        if (IsLoaded) Close();
    }
}
