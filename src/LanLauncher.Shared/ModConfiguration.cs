namespace LanLauncher.Shared;

// Defaults preserve the original installer + standalone launcher contract.
public sealed record ModConfiguration(string BaseGameId, string LauncherExe, string[] InstallerSteps,
    string Target = "Game", string TargetPath = "", string InstallMode = "Installer",
    string LaunchMode = "Own", string[]? ActivationFiles = null, string ActivationPath = "")
{
    public void Validate()
    {
        static bool Relative(string path) => !string.IsNullOrWhiteSpace(path) &&
            path.Split(['/', '\\']).All(part => part is not ("" or "." or "..") &&
                !part.EndsWith('.') && !part.EndsWith(' ') && part.IndexOfAny("<>:\"|?*\0".ToCharArray()) < 0);
        static bool Exe(string path) => Relative(path) && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(BaseGameId) || Target is not ("Game" or "Documents" or "Custom") ||
            TargetPath is null || ActivationPath is null || (Target == "Custom" && string.IsNullOrWhiteSpace(TargetPath)) ||
            InstallMode is not ("Installer" or "Zip") || LaunchMode is not ("Own" or "Base" or "Manual") ||
            (LaunchMode == "Own" && !Exe(LauncherExe)) || InstallerSteps is null ||
            InstallerSteps.Any(step => !Exe(step)) || (ActivationFiles ?? []).Any(path => !Relative(path)) ||
            (LaunchMode == "Manual" && ActivationFiles is { Length: > 0 }))
            throw new ArgumentException("Mod-Einstellungen prüfen. Paketpfade müssen relativ sein, Programme auf .exe enden. Bei manueller Aktivierung sind keine Startdateien möglich.");
    }
}
