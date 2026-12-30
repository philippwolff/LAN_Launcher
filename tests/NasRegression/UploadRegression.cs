using LanLauncher.Client;
using LanLauncher.Shared;

internal static class UploadRegression
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "LanLauncher-upload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "Games"));
        Directory.CreateDirectory(Path.Combine(root, "Mods"));
        try
        {
            var a = Path.Combine(root, "a.zip");
            var b = Path.Combine(root, "b.zip");
            var size = 512 * 1024;
            await File.WriteAllBytesAsync(a, Enumerable.Repeat((byte)42, size).ToArray());
            await File.WriteAllBytesAsync(b, Enumerable.Repeat((byte)78, size).ToArray());
            var tags = new GameTags([4], ["Strategie"]);
            var mod = new ModConfiguration("existing-main", "launcher.exe", ["setup.exe"]);
            var first = new UploadJob(a, "Spiel A", "1.0", tags, null);
            var second = new UploadJob(b, "Mod B", "2.0", new GameTags([8], ["Action"]), mod);
            var duplicate = new UploadJob(a, "Spiel A", "1.0", tags, null);
            tags.Genres[0] = "changed";
            tags.PlayerCounts[0] = 99;
            mod.InstallerSteps[0] = "changed.exe";
            check(first.Name == "Spiel A" && first.Version == "1.0" &&
                first.Tags.GetProperty("genres")[0].GetString() == "Strategie" &&
                first.Tags.GetProperty("playerCounts")[0].GetInt32() == 4 &&
                second.Mod!.Value.GetProperty("baseGameId").GetString() == "existing-main" &&
                second.Mod.Value.GetProperty("installerSteps")[0].GetString() == "setup.exe",
                "Upload jobs snapshot name, version, tags and nested mod arrays independently");
            check(first.RelativePath.StartsWith("Games/") && second.RelativePath.StartsWith("Mods/") &&
                first.RelativePath != duplicate.RelativePath && first.Id != duplicate.Id,
                "Same game and version use different package paths; mods target Mods");
            string Target(UploadJob job) => Path.Combine(root, job.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            var progressA = 0L;
            var progressB = 0L;
            using var rendezvous = new Barrier(2);
            void Report(ref long last, long bytes, long total)
            {
                if (bytes <= last || total != size) throw new Exception("Invalid per-job progress");
                if (last == 0 && !rendezvous.SignalAndWait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("Two upload copies did not overlap");
                last = bytes;
            }
            await Task.WhenAll(
                first.CopyToNasAsync(Target(first), (bytes, total) => Report(ref progressA, bytes, total), default),
                second.CopyToNasAsync(Target(second), (bytes, total) => Report(ref progressB, bytes, total), default));
            check(progressA == size && progressB == size &&
                File.ReadAllBytes(Target(first)).SequenceEqual(File.ReadAllBytes(a)) &&
                File.ReadAllBytes(Target(second)).SequenceEqual(File.ReadAllBytes(b)),
                "Two simultaneous transfers preserve their own payload and progress");
            using var cancel = new CancellationTokenSource();
            var other = new UploadJob(b, "Other", "3", new GameTags([], []), null);
            var canceled = duplicate.CopyToNasAsync(Target(duplicate), (_, _) => cancel.Cancel(), cancel.Token);
            var continuing = other.CopyToNasAsync(Target(other), (_, _) => { }, default);
            try { await canceled; throw new Exception("Expected canceled upload"); }
            catch (OperationCanceledException) { }
            await continuing;
            check(!File.Exists(Target(duplicate)) && File.Exists(Target(other)) &&
                !Directory.EnumerateFiles(root, "*.uploading-*", SearchOption.AllDirectories).Any(),
                "Canceling one upload removes only its own temporary file");
            try
            {
                await first.CopyToNasAsync(Target(first), (_, _) => { }, default);
                throw new Exception("Expected destination collision");
            }
            catch (IOException) { }
            check(File.ReadAllBytes(Target(first)).SequenceEqual(File.ReadAllBytes(a)) &&
                !Directory.EnumerateFiles(root, "*.uploading-*", SearchOption.AllDirectories).Any(),
                "Existing package is never overwritten; failed copy cleans its own temp file");
        }
        finally { Directory.Delete(root, true); }
    }
}
