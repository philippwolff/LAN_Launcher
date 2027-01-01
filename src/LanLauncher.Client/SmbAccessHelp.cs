using System.IO;
using System.Security;
using System.Text;

namespace LanLauncher.Client;

/// <summary>
/// Provides safe, actionable guidance for SMB access errors. Never changes existing
/// Windows SMB sessions or stores NAS credentials on behalf of the user.
/// </summary>
internal static class SmbAccessHelp
{
    internal static string Explain(Exception error, string? share, bool write)
    {
        if (error is OperationCanceledException) return "Übertragung abgebrochen.";
        if (error is not IOException and not UnauthorizedAccessException and not SecurityException and not System.ComponentModel.Win32Exception)
            return error.Message;

        var root = ShareRoot(share);
        var account = NasShareConnection.AccountName;
        var action = write ? "Schreibzugriff" : "Lesezugriff";
        var message = new StringBuilder();
        message.Append("NAS-").Append(action).Append(" fehlgeschlagen: ").Append(error.Message);
        if (NasNetworkOperations.ErrorCode(error) is { } code)
            message.Append(" (Windows-Fehler ").Append(code).Append(')');
        if (NasShareConnection.IsSessionConflict(error) && root is not null &&
            error is not NasShareConnection.SessionConflictException)
            return message.Append("\n").Append(NasShareConnection.ConnectionConflict(root).Message).ToString();
        if (NasNetworkOperations.IsTransient(error))
            return message.Append("\nTemporärer SMB-Netzwerkfehler; kein Nachweis für falsche Zugangsdaten. " +
                "Bestehende SMB-Verbindungen bleiben erhalten. Übertragung später erneut starten.").ToString();
        if (NasNetworkOperations.IsAuthenticationError(error))
            message.Append("\nDie NAS hat die Anmeldung abgelehnt.");
        else if (NasNetworkOperations.IsPermissionError(error))
            message.Append("\nDie Berechtigung für diese Datei oder diesen Ordner fehlt.");
        else
            return message.ToString();
        if (root is null) return message.ToString();
        message.Append("\n\nPrüfe die SMB-Verbindung in Windows PowerShell:");
        message.Append("\nnet use");
        message.Append("\n\nBei einem Berechtigungsproblem: Launcher und Explorer-Fenster mit NAS-Dateien schließen,");
        message.Append(" anschließend nur die betroffene Freigabe trennen:");
        message.Append("\nnet use ").Append(root).Append(" /delete");
        message.Append("\n\nDanach mit dem gemeinsamen NAS-Konto verbinden (Download und Upload):");
        message.Append("\nnet use ").Append(root).Append(" /user:").Append(account).Append(" *");
        message.Append("\n\nWindows erlaubt normalerweise keine parallelen NAS-Anmeldungen");
        message.Append(" mit verschiedenen Konten am selben Server. Bei einem Anmeldekonflikt ");
        message.Append("versucht der Launcher einmal, nur Verbindungen zum betroffenen NAS-Host ohne Zwang zu trennen.");
        return message.ToString();
    }

    private static string? ShareRoot(string? share)
    {
        if (string.IsNullOrWhiteSpace(share) || !share.StartsWith(@"\\", StringComparison.Ordinal))
            return null;
        var parts = share[2..].Split('\\');
        if (parts.Length < 2 || parts[0].Length == 0 || parts[1].Length == 0)
            return null;
        return @"\\" + parts[0] + @"\" + parts[1];
    }
}
