using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using LanLauncher.Shared;
using LanLauncher.Client.Logging;

namespace LanLauncher.Client;

internal partial class InstallationKeyWindow : Window, IDisposable
{
    private readonly string file;
    internal Func<string?, Task<KeyUsageResponse>>? SyncUsage { get; set; }
    internal sealed record Entry(string Line, string Fingerprint, bool Used = false, bool CanMark = false, bool Pending = false)
    {
        public bool Checked => Used || Pending;
        public string UsageLabel => Pending ? "Ausgewählt" : "Genutzt";
        public override string ToString() => "Produktschlüssel";
    }
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly SemaphoreSlim usageGate = new(1, 1);
    private string? pendingFingerprint;
    private bool marking;
    private bool statusConfirmed;
    private int generation;

    private InstallationKeyWindow(string root, string path, bool dark)
    {
        InitializeComponent();
        file = path;
        FileLabel.Text = Path.GetRelativePath(root, path);
        Left = Math.Max(SystemParameters.WorkArea.Left, SystemParameters.WorkArea.Right - Width - 12);
        Top = SystemParameters.WorkArea.Top + 12;
        Loaded += (_, _) => ThemeManager.Apply(dark);
        timer.Tick += async (_, _) =>
        {
            // Periodic reads never queue up; an explicitly confirmed mark does.
            if (usageGate.CurrentCount != 0 && pendingFingerprint is null && !marking)
                await RefreshUsageAsync();
        };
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
        pendingFingerprint = null;
        marking = false;
        statusConfirmed = false;
        MarkConfirmation.Visibility = Visibility.Collapsed;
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

    private void ApplyRowState(HashSet<string>? used = null)
    {
        if (Contents.ItemsSource is not Entry[] rows) return;
        var updated = rows.Select(row =>
        {
            var isUsed = used?.Contains(row.Fingerprint) ?? row.Used;
            return row with
            {
                Used = isUsed,
                Pending = !isUsed && pendingFingerprint == row.Fingerprint,
                CanMark = statusConfirmed && !isUsed && pendingFingerprint is null && !marking
            };
        }).ToArray();
        if (!rows.SequenceEqual(updated)) Contents.ItemsSource = updated;
        MarkConfirmation.Visibility = pendingFingerprint is null ? Visibility.Collapsed : Visibility.Visible;
        ConfirmMark.IsEnabled = !marking;
        CancelMark.IsEnabled = !marking;
    }

    private void Mark_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: Entry entry } box) return;
        // Restore the bound value without replacing its binding. The pending
        // selection is represented explicitly, not mistaken for a saved mark.
        box.SetCurrentValue(ToggleButton.IsCheckedProperty, entry.Checked);
        if (!entry.CanMark || !statusConfirmed || marking || pendingFingerprint is not null) return;
        pendingFingerprint = entry.Fingerprint;
        timer.Stop();
        ApplyRowState();
        UsageStatus.Text = "Auswahl noch nicht gespeichert.";
    }

    private void CancelMark_Click(object sender, RoutedEventArgs e)
    {
        if (marking) return;
        pendingFingerprint = null;
        ApplyRowState();
        UsageStatus.Text = statusConfirmed
            ? "Markierung abgebrochen. Haken gelten für alle Spieler."
            : "Serverstatus unbestätigt. Erneuter Abruf folgt.";
        if (IsLoaded && Details.IsVisible) timer.Start();
    }

    private async void ConfirmMark_Click(object sender, RoutedEventArgs e)
    {
        if (pendingFingerprint is not { } fingerprint || marking) return;
        var current = generation;
        marking = true;
        ApplyRowState();
        UsageStatus.Text = "Markierung wird gespeichert …";
        // An in-flight poll must finish before saving; do not silently discard a click.
        try { await RefreshUsageAsync(fingerprint); }
        finally
        {
            if (generation == current)
            {
                pendingFingerprint = null;
                marking = false;
                ApplyRowState();
                if (IsLoaded && Details.IsVisible) timer.Start();
            }
        }
    }

    internal async Task RefreshUsageAsync(string? mark = null)
    {
        var current = generation;
        await usageGate.WaitAsync();
        try
        {
            if (generation != current || SyncUsage is not { } sync || Contents.ItemsSource is not Entry[] rows) return;
            if (mark != null)
            {
                var selected = rows.FirstOrDefault(row => row.Fingerprint == mark);
                if (selected is null) return;
                if (selected.Used && statusConfirmed)
                {
                    UsageStatus.Text = "Dieser Schlüssel war bereits als genutzt markiert.";
                    return;
                }
                UsageStatus.Text = "Markierung wird gespeichert …";
            }
            var response = await sync(mark);
            if (generation != current) return;
            var used = response.Used.ToHashSet(StringComparer.Ordinal);
            if (mark is not null && !used.Contains(mark))
                throw new InvalidDataException("Der Server hat die Markierung nicht bestätigt.");
            statusConfirmed = true;
            var markedByOther = mark is null && !marking && pendingFingerprint is { } pending && used.Contains(pending);
            if (markedByOther) pendingFingerprint = null;
            ApplyRowState(used);
            UsageStatus.Text = response.AlreadyUsed || markedByOther ? "Dieser Schlüssel war bereits als genutzt markiert."
                : mark != null ? "Auf dem Server als genutzt gespeichert."
                : marking ? "Markierung wird gespeichert …"
                : pendingFingerprint != null ? "Auswahl noch nicht gespeichert."
                : "Haken gelten für alle Spieler. Aktualisierung alle 5 Sekunden.";
            if (markedByOther && IsLoaded && Details.IsVisible) timer.Start();
        }
        catch (Exception ex)
        {
            if (generation != current) return;
            statusConfirmed = false;
            ApplyRowState();
            // Do not log product keys, fingerprints, response bodies or raw request details.
            var reason = ex is HttpRequestException { StatusCode: { } code } ? "HTTP " + (int)code : ex.GetType().Name;
            ClientLog.Write(LogSeverity.WARN, "Produktschlüssel", (mark is null ? "Statusabruf" : "Markierung") +
                " fehlgeschlagen: " + reason);
            UsageStatus.Text = "Serverstatus unbestätigt (" + reason + "). Erneuter Abruf folgt.";
        }
        finally { usageGate.Release(); }
    }

    public void Dispose()
    {
        if (IsLoaded) Close();
    }
}
