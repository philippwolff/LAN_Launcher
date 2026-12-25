using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LanLauncher.Shared;

namespace LanLauncher.Client;

internal sealed class ModStore(string root)
{
    internal static readonly ModStore Local = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LANLauncher", "Mods"));

    internal record Content(string Path, string Hash, bool Owned);
    internal record Activation(string Source, string Destination);
    internal record Installed(string Id, ModConfiguration Config, string Target, Activation[] Activation);
    private record Inventory(Content[] Files, string[] Directories);
    private record Backup(string Destination, string? Original, string ActivatedHash);
    private record Active(string Id, Backup[] Backups);

    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static string Key(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
    private string Manifest(string id) => Path.Combine(root, Key(id) + ".mod");
    private string InventoryPath(string id) => Path.Combine(root, Key(id) + ".files");
    private Inventory FilesOf(Installed mod) => Read<Inventory>(InventoryPath(mod.Id));
    private string Journal(string baseId) => Path.Combine(root, Key(baseId) + ".active");
    internal bool Exists(string id) => File.Exists(Manifest(id));
    internal Installed? Get(string id) => Exists(id) ? Read<Installed>(Manifest(id)) : null;
    private static T Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllText(path))
        ?? throw new InvalidDataException("Ungültige Mod-Daten: " + path);
    private static void Save<T>(string path, T data)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(data));
        File.Move(temp, path, true);
    }

    internal static string ActivationFolder(ModConfiguration config, string target) =>
        Resolve(target, config.ActivationPath, true);

    private static string Resolve(string folder, string path, bool custom)
    {
        var expanded = Environment.ExpandEnvironmentVariables(path);
        if (Regex.IsMatch(expanded, "%[^%]+%") || (Path.IsPathRooted(expanded) &&
            (!custom || !Path.IsPathFullyQualified(expanded))) || expanded.StartsWith(@"\\?\") || expanded.StartsWith(@"\\.\"))
            throw new InvalidDataException("Pfad oder Umgebungsvariable prüfen: " + path);
        var full = Path.GetFullPath(expanded.Length == 0 ? "." : expanded, folder);
        if (!custom && Path.GetRelativePath(folder, full).Split(Path.DirectorySeparatorChar)[0] == "..")
            throw new InvalidDataException("Pfad außerhalb des Zielordners: " + path);
        return Path.TrimEndingDirectorySeparator(full);
    }

    internal static string Target(ModConfiguration config, string baseFolder)
    {
        config.Validate();
        var folder = config.Target == "Documents"
            ? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify)
            : baseFolder;
        if (string.IsNullOrEmpty(folder)) throw new IOException("Zielordner nicht verfügbar.");
        return Resolve(folder, config.TargetPath, config.Target == "Custom");
    }

    // Never follow a junction planted inside a shared target during install or removal.
    private void Check(string path)
    {
        if (Paths.Equals(path, root) || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Interner Mod-Speicher ist kein Installationsziel.");
        for (string? p = path; p != null; p = Path.GetDirectoryName(p))
        {
            if (File.Exists(p) || Directory.Exists(p))
            {
                if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0 &&
                    new FileInfo(p).LinkTarget != null)
                    throw new IOException("Verknüpfung im Mod-Pfad: " + p);
            }
        }
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private string Snapshot(string path)
    {
        var copy = Path.Combine(root, Guid.NewGuid().ToString("N"));
        File.Copy(path, copy);
        return copy;
    }

    private IEnumerable<Installed> All() => Directory.EnumerateFiles(root, "*.mod").Select(Read<Installed>);

    private FileStream Acquire()
    {
        Directory.CreateDirectory(root);
        return File.Open(Path.Combine(root, "store.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal void Install(string id, ModConfiguration config, string staging, string target)
    {
        config.Validate();
        using var lease = Acquire();
        if (Exists(id)) throw new IOException("Mod bereits installiert. Bitte zuerst deinstallieren.");
        var shared = new Dictionary<string, Content>(Paths);
        var directories = new HashSet<string>(Paths);
        var reserved = new HashSet<string>(Paths);
        foreach (var other in All())
        {
            var inventory = FilesOf(other);
            foreach (var file in inventory.Files) shared[file.Path] = file;
            directories.UnionWith(inventory.Directories);
            foreach (var entry in other.Activation)
                if (other.Config.BaseGameId != config.BaseGameId) reserved.Add(entry.Destination);
        }
        var activationFolder = ActivationFolder(config, target);
        var sources = new HashSet<string>(Paths);
        var destinations = new HashSet<string>(Paths);
        var activation = new List<Activation>();
        var initial = new List<Activation>();
        var files = new List<Content>();
        var created = new HashSet<string>(Paths);
        void Ensure(string folder)
        {
            Check(folder);
            for (var dir = folder; dir != null; dir = Path.GetDirectoryName(dir))
                if (!Directory.Exists(dir) || directories.Contains(dir)) created.Add(dir);
            Directory.CreateDirectory(folder);
        }
        try
        {
            foreach (var relative in config.ActivationFiles ?? [])
            {
                var source = Path.GetFullPath(relative, staging);
                var dest = Path.Combine(activationFolder, Path.GetFileName(source));
                Check(dest);
                if (!File.Exists(source) || !destinations.Add(dest) || reserved.Contains(dest) || shared.ContainsKey(dest))
                    throw new IOException("Fehlende oder kollidierende Aktivierungsdatei: " + relative);
                sources.Add(source);
                activation.Add(new(Snapshot(source), dest));
                // Extract a root config normally on a clean install, but never overwrite an existing profile here.
                if (config.InstallMode == "Zip" && Paths.Equals(dest, Path.Combine(target, relative)) && !File.Exists(dest))
                    initial.Add(activation[^1]);
            }
            if (config.InstallMode == "Zip")
            {
                foreach (var other in All()) reserved.UnionWith(other.Activation.Select(a => a.Destination));
                Ensure(target);
                foreach (var dir in Directory.EnumerateDirectories(staging, "*", SearchOption.AllDirectories))
                    Ensure(Path.Combine(target, Path.GetRelativePath(staging, dir)));
                foreach (var source in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
                {
                    if (sources.Contains(source)) continue;
                    var dest = Path.Combine(target, Path.GetRelativePath(staging, source));
                    Check(dest);
                    if (reserved.Contains(dest) || destinations.Contains(dest))
                        throw new IOException("Reservierte Konfigurationsdatei: " + dest);
                    var hash = Hash(source);
                    if (File.Exists(dest))
                    {
                        if (Hash(dest) != hash) throw new IOException("Abweichende Datei bereits vorhanden: " + dest);
                        files.Add(new(dest, hash, shared.TryGetValue(dest, out var existing) && existing.Owned && existing.Hash == hash));
                    }
                    else
                    {
                        File.Copy(source, dest);
                        files.Add(new(dest, hash, true));
                    }
                }
            }
            if (config.LaunchMode == "Own" && !File.Exists(Path.Combine(target, config.LauncherExe)))
                throw new FileNotFoundException("Mod-EXE fehlt: " + config.LauncherExe);
            if (initial.Count > 0 && !File.Exists(Journal(config.BaseGameId)))
            {
                Save(Journal(config.BaseGameId), new Active(id, initial.Select(a => new Backup(a.Destination, null, Hash(a.Source))).ToArray()));
                foreach (var item in initial) File.Copy(item.Source, item.Destination);
            }
            Save(InventoryPath(id), new Inventory(files.ToArray(), created.ToArray()));
            Save(Manifest(id), new Installed(id, config, target, activation.ToArray()));
        }
        catch
        {
            Restore(config.BaseGameId, id);
            foreach (var file in files.Where(f => f.Owned && !shared.ContainsKey(f.Path))) File.Delete(file.Path);
            foreach (var item in activation) File.Delete(item.Source);
            RemoveEmpty(created.Except(directories, Paths));
            throw;
        }
    }

    private static void Replace(string source, string destination)
    {
        var temp = destination + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.Copy(source, temp);
            File.Move(temp, destination, true);
        }
        finally { File.Delete(temp); }
    }

    // Persist the original state before touching the first file. A later base launch can recover after a crash.
    internal void PrepareLaunch(string id)
    {
        using var lease = Acquire();
        var mod = Get(id);
        var baseId = mod?.Config.BaseGameId ?? id;
        Restore(baseId);
        if (mod is null || mod.Activation.Length == 0) return;
        var backups = new List<Backup>();
        foreach (var item in mod.Activation)
        {
            Check(item.Destination);
            Directory.CreateDirectory(Path.GetDirectoryName(item.Destination)!);
            backups.Add(new(item.Destination, File.Exists(item.Destination) ? Snapshot(item.Destination) : null, Hash(item.Source)));
        }
        Save(Journal(baseId), new Active(id, backups.ToArray()));
        try
        {
            foreach (var item in mod.Activation) Replace(item.Source, item.Destination);
        }
        catch { Restore(baseId); throw; }
    }

    internal void Restore(string baseId, string? onlyMod = null)
    {
        var path = Journal(baseId);
        if (!File.Exists(path)) return;
        var active = Read<Active>(path);
        if (onlyMod != null && active.Id != onlyMod) return;
        foreach (var backup in active.Backups)
        {
            Check(backup.Destination);
            if (File.Exists(backup.Destination) && Hash(backup.Destination) != backup.ActivatedHash)
            {
                // A user or the game edited the profile. Keep those edits beside the restored original.
                if (backup.Original == null) continue;
                if (Hash(backup.Destination) != Hash(backup.Original))
                    File.Copy(backup.Destination, backup.Destination + "." + Guid.NewGuid().ToString("N") + ".bak");
            }
            if (backup.Original == null) File.Delete(backup.Destination);
            else Replace(backup.Original, backup.Destination);
        }
        File.Delete(path);
        foreach (var backup in active.Backups)
            if (backup.Original != null) File.Delete(backup.Original);
    }

    private void RemoveEmpty(IEnumerable<string> dirs)
    {
        foreach (var dir in dirs.OrderByDescending(d => d.Length))
        {
            Check(dir);
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
    }

    internal void Remove(string id)
    {
        using var lease = Acquire();
        var mod = Get(id) ?? throw new IOException("Mod-Verzeichnis fehlt.");
        Restore(mod.Config.BaseGameId, id);
        var inventory = FilesOf(mod);
        var others = All().Where(m => m.Id != id).Select(FilesOf).ToArray();
        var shared = others.SelectMany(m => m.Files).Select(f => f.Path).ToHashSet(Paths);
        foreach (var file in inventory.Files.Where(f => f.Owned && !shared.Contains(f.Path)))
        {
            Check(file.Path);
            if (File.Exists(file.Path) && Hash(file.Path) == file.Hash) File.Delete(file.Path);
        }
        RemoveEmpty(inventory.Directories.Except(others.SelectMany(m => m.Directories), Paths));
        File.Delete(Manifest(id));
        File.Delete(InventoryPath(id));
        foreach (var item in mod.Activation) File.Delete(item.Source);
    }
}
