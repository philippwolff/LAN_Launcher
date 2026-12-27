using LanLauncher.Client;
using LanLauncher.Server;
using LanLauncher.Shared;
using Microsoft.Extensions.Configuration;
using System.Text.Json;
using System.IO.Compression;

var root = Directory.CreateTempSubdirectory("LanMods-").FullName;
void Check(bool ok, string test)
{
    if (!ok) throw new Exception(test);
    Console.WriteLine("PASS: " + test);
}
try
{
    var store = new ModStore(Path.Combine(root, "store"));
    var config = new ModConfiguration("sins", "", [], "Documents",
        @"My Games\Ironclad Games\Sins of a Solar Empire Rebellion\Mods-Rebellion v1.85", "Zip", "Base", ["EnabledMods.txt"]);
    var server = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["StoragePath"] = root }).Build();
    var usage = new KeyUsageCatalog(server);
    var hash = new string('A', 64);
    var marks = Enumerable.Range(0, 4).AsParallel().Select(_ => usage.ReadOrMark("sins", hash)).ToArray();
    Check(marks.Count(m => !m.AlreadyUsed) == 1 && usage.ReadOrMark("other", null).Used.Length == 0 &&
        new KeyUsageCatalog(server).ReadOrMark("sins", null).Used.SequenceEqual([hash]), "Atomic usage and restart");
    var package = Path.Combine(root, "keys.zip");
    using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
    {
        using var writer = new StreamWriter(zip.CreateEntry("cod4 keys.txt").Open());
        writer.Write("UNUSED 1234\n\nDemo-Key 4321\n");
    }
    var marked = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("DEMOKEY4321"u8));
    usage.ReadOrMark("sins", marked);
    var overview = usage.Describe("sins", package);
    Check(overview.Length == 2 && overview[0] == new KeyUsageCatalog.UsedKey(3, "4321", marked[..12]) &&
        overview[1].Line == null && usage.Describe("sins", null).All(x => x.Suffix == null),
        "Windows masked key view and missing ZIP");
    new ModCatalog(server).Set("a", config);
    Check(JsonSerializer.Serialize(new ModCatalog(server).Get("a")) == JsonSerializer.Serialize(config), "Windows server persistence");
    var legacy = JsonSerializer.Deserialize<ModConfiguration>("""{"BaseGameId":"base","LauncherExe":"Mod.exe","InstallerSteps":["setup.exe"]}""")!;
    legacy.Validate();
    Check(legacy.InstallMode == "Installer" && legacy.LaunchMode == "Own" && ModStore.Target(legacy, root) == root, "Legacy defaults");
    Check(ModStore.Target(config, root) == Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments,
        Environment.SpecialFolderOption.DoNotVerify), config.TargetPath), "Known Documents folder");
    Environment.SetEnvironmentVariable("LAN_MOD_TEST", root);
    var target = ModStore.Target(config with { Target = "Custom", TargetPath = @"%LAN_MOD_TEST%\Mods" }, root);
    Check(target == ModStore.Target(config with { Target = "Custom", TargetPath = "Mods" }, root), "Custom variable and relative path");
    var staging = Path.Combine(root, "staging");
    const string shared = "Enhanced 4X Mod 1.881/common.dat";
    const string unique = "Star Wars Interregnum Beta 2.51/mod.dat";
    var archive = Path.Combine(root, "test.zip");
    using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
    {
        foreach (var name in new[] { shared, unique, "EnabledMods.txt", "existing.dat", "changed.dat" })
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write("A");
        }
    }
    ZipFile.ExtractToDirectory(archive, staging);
    Directory.CreateDirectory(target);
    string Dest(string file) => Path.Combine(target, file);
    var profile = Dest("EnabledMods.txt");
    File.WriteAllText(Dest("existing.dat"), "A");
    File.WriteAllText(profile, "Original");
    store.Install("a", config, staging, target);
    Check(File.Exists(Dest(unique)) && File.ReadAllText(profile) == "Original", "Direct ZIP, preserve original");
    File.Delete(Path.Combine(staging, unique));
    File.WriteAllText(Path.Combine(staging, "EnabledMods.txt"), "B");
    store.Install("b", config, staging, target);
    store.PrepareLaunch("a");
    Check(File.ReadAllText(profile) == "A", "A activation");
    store.PrepareLaunch("b");
    Check(File.ReadAllText(profile) == "B", "A to B");
    new ModStore(Path.Combine(root, "store")).PrepareLaunch("sins");
    Check(File.ReadAllText(profile) == "Original", "Restart and normal launch restore");
    store.PrepareLaunch("b");
    File.WriteAllText(Dest("changed.dat"), "user");
    store.Remove("a");
    Check(File.Exists(Dest(shared)) && !File.Exists(Dest(unique)) && File.ReadAllText(profile) == "B", "Shared file and active B preserved");
    store.Remove("b");
    Check(!File.Exists(Dest(shared)) && File.Exists(Dest("existing.dat")) && File.ReadAllText(Dest("changed.dat")) == "user"
        && File.ReadAllText(profile) == "Original", "Remove last owner, keep user files and restore");
    File.Delete(profile);
    File.Delete(Path.Combine(staging, "changed.dat"));
    store.Install("clean", config, staging, target);
    Check(File.ReadAllText(profile) == "B", "Clean ZIP includes EnabledMods.txt");
    store.PrepareLaunch("sins");
    Check(!File.Exists(profile), "Restore missing profile");
    store.Remove("clean");
    store.Install("manual", config with { LaunchMode = "Manual", ActivationFiles = [] }, staging, target);
    Check(File.Exists(profile) && store.Get("manual")!.Config.LaunchMode == "Manual", "Manual installation");
    store.Remove("manual");
    var custom = config with { ActivationPath = "config", ActivationFiles = ["EnabledMods.txt", "extra.ini"] };
    File.WriteAllText(Path.Combine(staging, "extra.ini"), "Extra");
    store.Install("custom", custom, staging, target);
    store.PrepareLaunch("custom");
    Check(File.ReadAllText(Dest("config/EnabledMods.txt")) == "B" && File.ReadAllText(Dest("config/extra.ini")) == "Extra",
        "Multiple files in separate activation folder");
    File.WriteAllText(Dest("config/extra.ini"), "customized");
    store.Remove("custom");
    Check(!File.Exists(Dest("config/EnabledMods.txt")) && File.ReadAllText(Dest("config/extra.ini")) == "customized",
        "Do not delete edited profile on uninstall");
    File.WriteAllText(Dest("existing.dat"), "foreign");
    try { store.Install("collision", config, staging, target); throw new Exception("Conflict expected"); }
    catch (IOException) { Check(!store.Exists("collision") && File.ReadAllText(Dest("existing.dat")) == "foreign", "Conflicting file protected"); }
    try { (config with { ActivationFiles = ["../outside"] }).Validate(); throw new Exception("Traversal"); }
    catch (ArgumentException) { Check(true, "Reject activation traversal"); }
}
finally { Directory.Delete(root, true); }
