using System.IO;
using System.Text.Json;
using LanLauncher.Shared;

namespace LanLauncher.Client;

/// <summary>A snapshot of one upload, independent of the editable upload form.</summary>
internal sealed class UploadJob
{
    internal string Id { get; } = Guid.NewGuid().ToString("N");
    internal string FilePath { get; }
    internal string Name { get; }
    internal string Version { get; }
    internal JsonElement Tags { get; }
    internal JsonElement? Mod { get; }
    internal bool IsMod => Mod.HasValue;
    internal string Title => Name + " (v" + Version + ")";
    internal string RelativePath { get; }

    internal UploadJob(string filePath, string name, string version, GameTags tags, ModConfiguration? mod)
    {
        FilePath = filePath;
        Name = name.Trim();
        Version = version.Trim();
        // Serialize now, including nested arrays. Subsequent edits cannot change this job.
        Tags = JsonSerializer.SerializeToElement(tags, JsonSerializerOptions.Web);
        Mod = mod is null ? null : JsonSerializer.SerializeToElement(mod, JsonSerializerOptions.Web);
        var safeName = new string(Name.Select(ch =>
            char.IsLetterOrDigit(ch) || ch is '-' or '_' or ' ' ? ch : '_').ToArray()).Trim(' ', '.', '_');
        if (safeName.Length == 0) safeName = "Spiel";
        if (safeName.Length > 70) safeName = safeName[..70].TrimEnd();
        var safeVersion = new string(Version.Select(ch =>
            char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_').ToArray());
        if (safeVersion.Length > 24) safeVersion = safeVersion[..24];
        RelativePath = (IsMod ? "Mods/" : "Games/") + safeName + "_v" + safeVersion +
            "_" + Id + Path.GetExtension(FilePath).ToLowerInvariant();
    }

    internal object Registration => new { id = Id, name = Name, version = Version, description = "", relativePath = RelativePath };

    // The destination is published only after closing the complete temporary file.
    // Every job owns its own temporary file and cancellation token.
    internal Task CopyToNasAsync(string target, Action<long, long> progress, CancellationToken token) =>
        Task.Run(async () =>
        {
            var temp = target + ".uploading-" + Guid.NewGuid().ToString("N");
            var created = false;
            try
            {
                token.ThrowIfCancellationRequested();
                await using (var source = new FileStream(FilePath, FileMode.Open,
                    FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
                await using (var destination = new FileStream(temp, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
                {
                    created = true;
                    var buffer = new byte[128 * 1024];
                    long sent = 0;
                    var total = source.Length;
                    int read;
                    while ((read = await source.ReadAsync(buffer, token)) != 0)
                    {
                        await destination.WriteAsync(buffer.AsMemory(0, read), token);
                        sent += read;
                        progress(sent, total);
                    }
                    await destination.FlushAsync(token);
                }
                token.ThrowIfCancellationRequested();
                File.Move(temp, target); // Never overwrite another upload.
                created = false;
            }
            finally
            {
                if (created) File.Delete(temp);
            }
        }, token);
}
