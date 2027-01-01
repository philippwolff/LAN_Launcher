using System.IO;

namespace LanLauncher.Client;

/// <summary>Stage ZIP files next to their final installation folder so publication is a same-volume rename.</summary>
internal static class ZipInstallDirectory
{
    internal static string CreateStagingDirectory(string installRoot, string targetFolder)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot));
        var target = Path.GetFullPath(targetFolder);
        if (!string.Equals(Path.GetDirectoryName(target), root, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Der Spielordner muss unmittelbar im gewählten Installationsordner liegen.");

        EnsureTargetAvailable(target);
        // The configured installation root may not exist yet on a new Windows client.
        Directory.CreateDirectory(root);
        var stage = Path.Combine(root, ".LANLauncher-Install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        return stage;
    }

    internal static void Publish(string stagingFolder, string targetFolder)
    {
        var stage = Path.GetFullPath(stagingFolder);
        var target = Path.GetFullPath(targetFolder);
        if (!string.Equals(Path.GetDirectoryName(stage), Path.GetDirectoryName(target),
                StringComparison.OrdinalIgnoreCase) || string.Equals(stage, target, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Temporärer Spielordner und Ziel müssen im selben Installationsordner liegen.");

        // Check again after extraction. Another installation may have filled the target in the meantime.
        EnsureTargetAvailable(target);
        if (Directory.Exists(target))
            Directory.Delete(target, recursive: false); // Only a genuinely empty directory can be removed.
        Directory.Move(stage, target); // No overwrite, no drive-to-drive move.
    }

    private static void EnsureTargetAvailable(string target)
    {
        if (File.Exists(target))
            throw new IOException("Der Spielordner ist bereits als Datei vorhanden: " + target);
        if (!Directory.Exists(target)) return;
        if ((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Der Spielordner ist eine Verknüpfung und wird nicht ersetzt: " + target);
        if (Directory.EnumerateFileSystemEntries(target).Any())
            throw new IOException("Der Zielordner ist nicht leer: " + target);
    }
}
