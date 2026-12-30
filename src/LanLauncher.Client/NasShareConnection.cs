using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace LanLauncher.Client;

/// <summary>Connects to the NAS with one account for both reading and writing. Credentials are managed by Windows.</summary>
internal static class NasShareConnection
{
    // Keep the existing writable account and its Windows credential target.
    // The launcher admin role is separate from the SMB identity.
    internal const string AccountName = "launcher_admin";
    private const int ErrorNotConnected = 2250;
    private const int ErrorMoreData = 234;
    private const int ResourceTypeDisk = 1;
    private const int ErrorAlreadyAssigned = 85;
    private const int ErrorSessionCredentialConflict = 1219;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public int Scope;
        public int Type;
        public int DisplayType;
        public int Usage;
        public string? LocalName;
        public string? RemoteName;
        public string? Comment;
        public string? Provider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetAddConnection2W")]
    private static extern int WNetAddConnection2(ref NetResource resource,
        string? password, string? username, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetGetUserW")]
    private static extern int WNetGetUser(string remoteName, StringBuilder userName, ref int length);

    internal static bool IsSharedAccount(string? userName)
    {
        if (string.IsNullOrEmpty(userName)) return false;
        // Windows may return SERVER\username rather than just username.
        var name = userName[(userName.LastIndexOf('\\') + 1)..];
        return string.Equals(name, AccountName, StringComparison.OrdinalIgnoreCase);
    }

    private static string? ConnectedUser(string share)
    {
        var length = 256;
        var name = new StringBuilder(length);
        var result = WNetGetUser(ShareRoot(share), name, ref length);
        if (result == ErrorMoreData && length is > 0 and <= 32768)
        {
            name = new StringBuilder(length);
            result = WNetGetUser(ShareRoot(share), name, ref length);
        }
        if (result == ErrorNotConnected) return null;
        if (result != 0)
            throw new Win32Exception(result, "Vorhandene SMB-Anmeldung konnte nicht geprüft werden: " +
                new Win32Exception(result).Message + " (Fehler " + result + ").");
        return name.ToString();
    }

    internal static IOException ConnectionConflict(string share) => new(
        "Eine SMB-Sitzung mit anderen NAS-Zugangsdaten ist bereits aktiv. Download und Upload " +
        "verwenden jetzt beide " + AccountName + ". Prüfe die Verbindungen mit 'net use', " +
        "schließe offene NAS-Dateien und trenne einmalig " +
        "die betroffene Freigabe mit 'net use \"" + ShareRoot(share) + "\" /delete'. " +
        "Verbinde danach erneut mit dem Launcher. Bestehende Sitzungen werden nicht automatisch getrennt.");

    internal static bool TryReuseConnection(string share, bool requireWrite, NasPreparation? preparation = null)
    {
        // The permission probe also supports local test directories.
        if (!share.StartsWith(@"\\", StringComparison.Ordinal))
            return HasRequiredAccess(share, requireWrite, preparation);

        var userName = Step(preparation, "Vorhandenes NAS-Konto prüfen: WNetGetUser", () => ConnectedUser(share));
        return VerifyAndProbeConnection(share, userName, requireWrite,
            () => HasRequiredAccess(share, requireWrite, preparation));
    }

    // Keep connection identity and filesystem access independent of the launcher role.
    internal static bool VerifyAndProbeConnection(string share, string? userName, bool requireWrite, Func<bool> probe)
    {
        if (userName is null) return false;
        if (!IsSharedAccount(userName)) throw ConnectionConflict(share);

        if (!probe())
            throw new UnauthorizedAccessException("Die NAS-Anmeldung mit " + AccountName +
                " besteht bereits, aber der erforderliche " + (requireWrite ? "Schreibzugriff" : "Lesezugriff") +
                " fehlt auf " + share + ".");
        return true;
    }

    internal static bool HasRequiredAccess(string share, bool requireWrite, NasPreparation? preparation = null)
    {
        try
        {
            // Existence alone does not prove permission to list game packages.
            var directory = Path.Combine(share, "Games");
            var entries = Step(preparation, "Verzeichnisauflistung: Enumerator öffnen für " + directory,
                () => Directory.EnumerateFileSystemEntries(directory).GetEnumerator());
            try
            {
                Step(preparation, "Verzeichnisauflistung: ersten Eintrag lesen (MoveNext) für " + directory,
                    () => entries.MoveNext());
            }
            finally { Step(preparation, "Verzeichnisauflistung: Enumerator schließen für " + directory, entries.Dispose); }
            if (requireWrite) return CanWrite(share, preparation);
            preparation?.Report("Leseprüfung erfolgreich; bestehender Windows-Zugriff wird wiederverwendet.");
            return true;
        }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException ex) when (NasNetworkOperations.IsAuthenticationError(ex) || NasNetworkOperations.IsPermissionError(ex)) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    // WNet authenticates the SMB share, while file access uses the complete target UNC.
    internal static string ShareRoot(string target) =>
        @"\\" + string.Join("\\", target.Substring(2).Split('\\').Take(2));

    internal static void EnsureConnected(string share, bool requireWrite, string? password = null,
        bool accessAlreadyChecked = false, NasPreparation? preparation = null)
    {
        if (!accessAlreadyChecked && TryReuseConnection(share, requireWrite, preparation)) return;

        var resource = new NetResource { Type = ResourceTypeDisk, RemoteName = ShareRoot(share) };
        // One explicit identity independent of the launcher role and transfer direction.
        var result = Step(preparation, "SMB-Verbindungsaufbau: WNetAddConnection2 als " + AccountName,
            () => WNetAddConnection2(ref resource, password, AccountName, 0));
        preparation?.Report("WNetAddConnection2 beendet mit Windows-Code " + result);
        if (result != 0 && result != ErrorAlreadyAssigned)
        {
            if (result == ErrorSessionCredentialConflict)
                throw ConnectionConflict(share);
            throw new Win32Exception(result, "NAS-Anmeldung als " + AccountName + " fehlgeschlagen: " +
                new Win32Exception(result).Message + " (Fehler " + result + ").");
        }

        // Even ERROR_ALREADY_ASSIGNED must not silently reuse the legacy reader account.
        if (!TryReuseConnection(share, requireWrite, preparation))
            throw new IOException("Die gemeinsame NAS-Anmeldung konnte nach dem Verbindungsaufbau nicht bestätigt werden.");
    }

    internal static bool IsCredentialError(Exception ex) => NasNetworkOperations.IsAuthenticationError(ex) ||
        NasNetworkOperations.IsPermissionError(ex);

    private static bool CanWrite(string share, NasPreparation? preparation)
    {
        // Check the actual game upload directory, not only the share root.
        var directory = Path.Combine(share, "Games");
        var probe = Path.Combine(directory, ".lanlauncher-write-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var stream = Step(preparation, "Schreibprüfung: Testdatei anlegen in " + directory,
                () => new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None));
            Step(preparation, "Schreibprüfung: Testdatei schließen", stream.Dispose);
            return true;
        }
        catch (IOException ex) when (NasNetworkOperations.IsAuthenticationError(ex) || NasNetworkOperations.IsPermissionError(ex)) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        finally
        {
            try { Step(preparation, "Schreibprüfung: Testdatei löschen", () => File.Delete(probe)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static T Step<T>(NasPreparation? preparation, string operation, Func<T> action) =>
        preparation is null ? action() : preparation.Step(operation, action);

    private static void Step(NasPreparation? preparation, string operation, Action action)
    {
        if (preparation is null) action();
        else preparation.Step(operation, action);
    }
}
