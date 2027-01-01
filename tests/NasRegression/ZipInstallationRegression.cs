using System.IO.Compression;
using LanLauncher.Client;

internal static class ZipInstallationRegression
{
    internal static void Run(Action<bool, string> check)
    {
        var sandbox = Directory.CreateTempSubdirectory("LanLauncher-zip-").FullName;
        try
        {
            var archivePath = Path.Combine(sandbox, "portable.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(archive.CreateEntry("game.exe").Open()))
                    writer.Write("test executable placeholder");
                using (var writer = new StreamWriter(archive.CreateEntry("data/level.txt").Open()))
                    writer.Write("test level");
            }

            var root = Path.Combine(sandbox, "missing", "Games");
            var target = Path.Combine(root, "Portable Game");
            var stage = ZipInstallDirectory.CreateStagingDirectory(root, target);
            check(Directory.Exists(root) && Directory.Exists(stage) &&
                Path.GetDirectoryName(stage) == Path.GetDirectoryName(target) && !Directory.Exists(target),
                "ZIP staging creates missing install root and stays on target volume");
            // Keep the staging area distinct and exercise extraction, then actual publication.
            ZipFile.ExtractToDirectory(archivePath, stage);
            ZipInstallDirectory.Publish(stage, target);
            check(!Directory.Exists(stage) &&
                File.ReadAllText(Path.Combine(target, "game.exe")) == "test executable placeholder" &&
                File.ReadAllText(Path.Combine(target, "data", "level.txt")) == "test level",
                "Portable ZIP installs to missing game folder with nested files intact");

            var emptyTarget = Directory.CreateDirectory(Path.Combine(root, "Empty Game")).FullName;
            stage = ZipInstallDirectory.CreateStagingDirectory(root, emptyTarget);
            ZipFile.ExtractToDirectory(archivePath, stage);
            ZipInstallDirectory.Publish(stage, emptyTarget);
            check(!Directory.Exists(stage) && File.Exists(Path.Combine(emptyTarget, "game.exe")),
                "An existing empty game folder does not prevent ZIP installation");

            try
            {
                ZipInstallDirectory.CreateStagingDirectory(root, target);
                throw new Exception("Non-empty game folder accepted");
            }
            catch (IOException) { }
            check(File.ReadAllText(Path.Combine(target, "data", "level.txt")) == "test level",
                "An existing installed game remains untouched");

            var raceTarget = Path.Combine(root, "Concurrent Game");
            stage = ZipInstallDirectory.CreateStagingDirectory(root, raceTarget);
            ZipFile.ExtractToDirectory(archivePath, stage);
            Directory.CreateDirectory(raceTarget);
            File.WriteAllText(Path.Combine(raceTarget, "keep.txt"), "keep");
            try
            {
                ZipInstallDirectory.Publish(stage, raceTarget);
                throw new Exception("Target filled during extraction was replaced");
            }
            catch (IOException) { }
            check(File.ReadAllText(Path.Combine(raceTarget, "keep.txt")) == "keep" &&
                File.Exists(Path.Combine(stage, "game.exe")),
                "A target populated during extraction is never overwritten");
            Directory.Delete(stage, recursive: true);

            try
            {
                ZipInstallDirectory.CreateStagingDirectory(root, Path.Combine(root, ".."));
                throw new Exception("Parent directory accepted as a game destination");
            }
            catch (IOException) { }
            check(!Directory.EnumerateDirectories(root, ".LANLauncher-Install-*").Any(),
                "Invalid or occupied game destinations leave no stray temporary folders");
        }
        finally { Directory.Delete(sandbox, recursive: true); }
    }
}
