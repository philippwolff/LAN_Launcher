using System.IO;
using System.Text.Json;

namespace LanLauncher.Client;

public sealed class LauncherSettings
{
    public Dictionary<string, LanLauncher.Shared.ModConfiguration> DownloadedMods { get; set; } = new();
    public Dictionary<string, string> DownloadedPackages { get; set; } = new();
    public Dictionary<string, string> InstallerTypes { get; set; } = new();
    public Dictionary<string, LanLauncher.Shared.GameInfo> KnownGames { get; set; } = new();
    public string? LastOpenedGameId { get; set; }
    public string? LastSuccessfulServer { get; set; }
    public Dictionary<string, string> InstalledExecutables { get; set; } = new();
    public Dictionary<string, List<GameLaunchOption>> AdditionalExecutables { get; set; } = new();
    public Dictionary<string, string> CompatibilityModes { get; set; } = new();
    public bool RunAsAdministrator { get; set; }
    public bool DarkMode { get; set; }
    public int LogMaxTotalMiB { get; set; } = 20;
    public HashSet<string> HiddenGameIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string InstallDirectory { get; set; } = @"C:\LAN_Launcher_Server\Games";
    public string DownloadDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    private static string SettingsFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LANLauncher", "settings.json");

    public static LauncherSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFile))
                return JsonSerializer.Deserialize<LauncherSettings>(File.ReadAllText(SettingsFile)) ?? new();
        }
        catch (Exception) { /* Invalid/missing settings fall back to defaults. */ }
        return new LauncherSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
        var temporary = SettingsFile + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, SettingsFile, true);
    }
}

public sealed record GameLaunchOption(string Name, string ExecutablePath);
