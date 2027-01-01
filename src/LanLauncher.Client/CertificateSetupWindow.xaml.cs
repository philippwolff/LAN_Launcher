using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace LanLauncher.Client;

public partial class CertificateSetupWindow : Window
{
    private readonly string server;
    private readonly CancellationTokenSource lifetime = new();
    private byte[]? certificateBytes;
    private bool busy;

    public CertificateSetupWindow(string server, bool dark)
    {
        InitializeComponent();
        this.server = server;
        ServerAddress.Text = "Server: " + server;
        Feedback.Text = "Noch keine Zertifikatdatei geladen.";
        Loaded += (_, _) => ThemeManager.Apply(dark);
        Closed += (_, _) => lifetime.Cancel();
    }

    private void SetBusy(bool value)
    {
        busy = value;
        DownloadButton.IsEnabled = SelectButton.IsEnabled = !value;
        InstallButton.IsEnabled = !value && certificateBytes is not null;
    }

    private void SetFile(byte[] bytes)
    {
        certificateBytes = bytes;
        ActualHashBox.Text = LauncherCertificate.FileHash(bytes);
        Feedback.Text = "Zertifikatdatei geladen. Bitte den unabhängigen Prüfwert des Administrators eingeben.";
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        SetBusy(true);
        certificateBytes = null;
        ActualHashBox.Clear();
        Feedback.Text = "Öffentliches Zertifikat wird vom Server geladen …";
        try { SetFile(await LauncherCertificate.DownloadAsync(server, lifetime.Token)); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Feedback.Text = "Download nicht möglich: " + ex.Message; }
        finally { if (!lifetime.IsCancellationRequested) SetBusy(false); }
    }

    private async void Select_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var dialog = new OpenFileDialog
        {
            Title = "Öffentliches CA-Zertifikat auswählen",
            Filter = "Zertifikatdateien (*.crt;*.cer;*.pem)|*.crt;*.cer;*.pem",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;
        SetBusy(true);
        certificateBytes = null;
        ActualHashBox.Clear();
        try
        {
            await using var file = File.OpenRead(dialog.FileName);
            SetFile(await LauncherCertificate.ReadLimitedAsync(file, lifetime.Token));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Feedback.Text = "Datei nicht lesbar: " + ex.Message; }
        finally { if (!lifetime.IsCancellationRequested) SetBusy(false); }
    }

    private void Install_Click(object sender, RoutedEventArgs e)
    {
        if (busy || certificateBytes is null) return;
        try
        {
            using var certificate = LauncherCertificate.Verify(certificateBytes, ExpectedHashBox.Text);
            var consent = MessageBox.Show(this,
                "Der Prüfwert stimmt überein. Soll Windows diesem CA-Zertifikat vertrauen?\n\n" +
                certificate.Subject + "\n\n" +
                "Das Zertifikat wird nur für dein Windows-Benutzerkonto installiert. Windows vertraut dieser CA danach auch außerhalb des Launchers. " +
                "Bestätige nur, wenn der unabhängige Prüfwert von deinem eigenen vertrauenswürdigen Administrator stammt.",
                "Windows-Vertrauensspeicher", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (consent != MessageBoxResult.Yes) return;
            LauncherCertificate.InstallVerified(certificate);
            DialogResult = true;
        }
        catch (Exception ex) { Feedback.Text = "Zertifikat nicht installiert: " + ex.Message; }
    }
}
