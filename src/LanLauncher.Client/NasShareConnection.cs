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
    private const int ErrorNoMoreItems = 259;
    private const int ResourceConnected = 1;

    internal sealed class SessionConflictException : IOException
    {
        internal SessionConflictException(string message) : base(message)
        {
            HResult = unchecked((int)0x80070000) | ErrorSessionCredentialConflict;
        }
    }

    internal record NetworkConnection(string? RemoteName, string? LocalName);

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

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetOpenEnumW")]
    private static extern int WNetOpenEnum(int scope, int type, int usage, IntPtr resource, out IntPtr handle);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetEnumResourceW")]
    private static extern int WNetEnumResource(IntPtr handle, ref uint count, IntPtr buffer, ref int bufferSize);

    [DllImport("mpr.dll")]
    private static extern int WNetCloseEnum(IntPtr handle);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetCancelConnection2W")]
    private static extern int WNetCancelConnection2(string name, int flags, [MarshalAs(UnmanagedType.Bool)] bool force);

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
        if (result == ErrorSessionCredentialConflict) throw ConnectionConflict(share);
        if (result != 0)
            throw new Win32Exception(result, "Vorhandene SMB-Anmeldung konnte nicht geprüft werden: " +
                new Win32Exception(result).Message + " (Fehler " + result + ").");
        return name.ToString();
    }

    internal static SessionConflictException ConnectionConflict(string share) => new(
        "Eine SMB-Sitzung mit anderen NAS-Zugangsdaten ist aktiv. Download und Upload " +
        "verwenden beide " + AccountName + ". Der Launcher versucht einmal, die Verbindungen " +
        "zu diesem NAS-Host zu trennen und sich neu anzumelden. Bleibt der Konflikt bestehen, " +
        "schließe offene NAS-Dateien, prüfe die Verbindungen mit 'net use' und trenne bei Bedarf " +
        "die betroffene Freigabe mit 'net use \"" + ShareRoot(share) + "\" /delete'. " +
        "Verbindungen zu anderen Hosts werden nicht getrennt.");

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
        NasPreparation? preparation = null, CancellationToken token = default)
    {
        ConnectWithRecovery(() =>
        {
            token.ThrowIfCancellationRequested();
            // Recheck after obtaining credentials; an Explorer or other process may have
            // changed the session while the login dialog was open.
            if (TryReuseConnection(share, requireWrite, preparation)) return;
            token.ThrowIfCancellationRequested();

            var resource = new NetResource { Type = ResourceTypeDisk, RemoteName = ShareRoot(share) };
            // One explicit identity independent of the launcher role and transfer direction.
            var result = Step(preparation, "SMB-Verbindungsaufbau: WNetAddConnection2 als " + AccountName,
                () => WNetAddConnection2(ref resource, password, AccountName, 0));
            preparation?.Report("WNetAddConnection2 beendet mit Windows-Code " + result);
            token.ThrowIfCancellationRequested();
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
        }, () =>
        {
            if (string.IsNullOrEmpty(password)) throw ConnectionConflict(share);
            preparation?.Report("SMB-Anmeldekonflikt 1219: Verbindungen zum NAS-Host trennen (ohne Zwang)");
            var connections = Step(preparation, "Bestehende SMB-Verbindungen auflisten", EnumerateConnections);
            DisconnectTargets(DisconnectTargetsForHost(share, connections), (name, flags, force) =>
                Step(preparation, "SMB-Verbindung trennen: " + name,
                    () => WNetCancelConnection2(name, flags, force)), token);
            preparation?.Report("NAS-Anmeldung wird nach dem Trennen einmal wiederholt.");
        }, token);
    }

    // Only the specific Windows credential conflict permits a single reconnect.
    // Other errors (bad password, permissions, network timeout) must never disconnect sessions.
    internal static void ConnectWithRecovery(Action connect, Action disconnect, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { connect(); }
        catch (Exception ex) when (IsSessionConflict(ex))
        {
            token.ThrowIfCancellationRequested();
            disconnect();
            token.ThrowIfCancellationRequested();
            connect();
        }
    }

    internal static bool IsSessionConflict(Exception ex) =>
        ex is SessionConflictException || NasNetworkOperations.ErrorCode(ex) == ErrorSessionCredentialConflict;

    private static List<NetworkConnection> EnumerateConnections()
    {
        var result = WNetOpenEnum(ResourceConnected, ResourceTypeDisk, 0, IntPtr.Zero, out var handle);
        if (result != 0)
            throw new IOException("Bestehende SMB-Verbindungen konnten nicht aufgelistet werden (Windows-Fehler " +
                result + "). Keine Verbindungen wurden getrennt.");
        var connections = new List<NetworkConnection>();
        try
        {
            var capacity = 16 * 1024;
            while (true)
            {
                var buffer = Marshal.AllocHGlobal(capacity);
                try
                {
                    uint count = uint.MaxValue;
                    var size = capacity;
                    result = WNetEnumResource(handle, ref count, buffer, ref size);
                    if (result == ErrorNoMoreItems) break;
                    if (result == ErrorMoreData)
                    {
                        if (capacity >= 1024 * 1024 || size > 1024 * 1024)
                            throw new IOException("SMB-Verbindungsliste ist zu groß; keine Verbindungen wurden getrennt.");
                        capacity = Math.Min(1024 * 1024, Math.Max(capacity * 2, size));
                        continue;
                    }
                    if (result != 0)
                        throw new IOException("SMB-Verbindungen konnten nicht vollständig aufgelistet werden (Windows-Fehler " +
                            result + "). Keine Verbindungen wurden getrennt.");
                    if (count == 0) break;
                    var resourceSize = Marshal.SizeOf<NetResource>();
                    if (count > capacity / resourceSize)
                        throw new IOException("Windows lieferte eine ungültige SMB-Verbindungsliste.");
                    for (var i = 0; i < count; i++)
                    {
                        var resource = Marshal.PtrToStructure<NetResource>(IntPtr.Add(buffer, checked(i * resourceSize)));
                        connections.Add(new(resource.RemoteName, resource.LocalName));
                    }
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }
        finally { WNetCloseEnum(handle); }
        return connections;
    }

    private static string? UncHost(string? name)
    {
        if (name is null || !name.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        var parts = name[2..].Split('\\');
        return parts.Length >= 2 && parts[0].Length > 0 && parts[1].Length > 0
            ? parts[0].TrimEnd('.') : null;
    }

    // Windows enforces one credential set per server, not per share. Include other
    // shares on this exact host (and their mapped drive letters), never unrelated hosts.
    internal static string[] DisconnectTargetsForHost(string share, IEnumerable<NetworkConnection> connections)
    {
        var host = UncHost(share) ?? throw new ArgumentException("NAS-Freigabe muss ein UNC-Pfad sein.", nameof(share));
        var sameHost = connections.Where(c =>
            string.Equals(UncHost(c.RemoteName), host, StringComparison.OrdinalIgnoreCase)).ToArray();
        return sameHost.Where(c => !string.IsNullOrEmpty(c.LocalName)).Select(c => c.LocalName!)
            .Concat(sameHost.Select(c => ShareRoot(c.RemoteName!)))
            // A deviceless connection or IPC session can be absent from the enumeration.
            .Append(ShareRoot(share))
            .Append(@"\\" + share[2..].Split('\\')[0] + @"\IPC$")
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static void DisconnectTargets(IEnumerable<string> names, Func<string, int, bool, int> cancel,
        CancellationToken token)
    {
        foreach (var name in names)
        {
            token.ThrowIfCancellationRequested();
            // Don't change persistent drive mappings or force the closure of open files.
            var result = cancel(name, 0, false);
            if (result != 0 && result != ErrorNotConnected)
                throw new IOException("Die SMB-Verbindung " + name + " konnte nicht ohne Zwang getrennt werden: " +
                    new Win32Exception(result).Message + " (Windows-Fehler " + result + "). " +
                    "Bitte offene Dateien und Explorer-Fenster auf dieser NAS schließen und erneut verbinden. " +
                    "Andere NAS-Verbindungen werden nicht erzwungen getrennt.");
        }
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
