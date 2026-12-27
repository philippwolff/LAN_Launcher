using System.Text.Json;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using LanLauncher.Shared;

namespace LanLauncher.Server;

public sealed class KeyUsageCatalog(IConfiguration configuration)
{
    private readonly object gate = new();
    private readonly string file = Path.Combine(configuration["StoragePath"] ??
        Path.Combine(AppContext.BaseDirectory, "Storage"), "key-usage.json");

    public record UsedKey(int? Line, string? Suffix, string Reference);

    public UsedKey[] Describe(string gameId, string? package)
    {
        var used = ReadOrMark(gameId, null).Used.ToHashSet(StringComparer.Ordinal);
        if (used.Count == 0) return [];
        var matches = new Dictionary<string, UsedKey>();
        if (package != null && package.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var archive = ZipFile.OpenRead(package);
                var entry = archive.Entries
                    .Where(e => e.FullName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) &&
                        Path.GetFileNameWithoutExtension(e.FullName.Replace('\\', '/')).Split(' ', '-', '_', '.')
                            .Last().ToLowerInvariant() is "key" or "keys" or "cdkey" or "cdkeys" or
                            "serial" or "serials" or "productkey" or "produktschlüssel")
                    .OrderBy(e => e.FullName.Count(c => c is '/' or '\\'))
                    .ThenBy(e => e.FullName, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                if (entry is { Length: <= 65536, CompressedLength: <= 131072 })
                {
                    using var stream = entry.Open();
                    var buffer = new byte[65537];
                    var count = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
                    if (count > 65536) throw new InvalidDataException();
                    using var reader = new StreamReader(new MemoryStream(buffer, 0, count));
                    int number = 0;
                    while (reader.ReadLine() is { } line)
                    {
                        number++;
                        var key = string.Concat(line.Where(c => !char.IsWhiteSpace(c) && c != '-')).ToUpperInvariant();
                        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
                        if (used.Contains(digest))
                            matches.TryAdd(digest, new(number, key.Length >= 8 ? key[^4..] : null, digest[..12]));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
            {
                // Still show saved references if the package is missing or unreadable.
            }
        }
        return used.Select(hash => matches.GetValueOrDefault(hash) ?? new UsedKey(null, null, hash[..12]))
            .OrderBy(item => item.Line ?? int.MaxValue).ThenBy(item => item.Reference).ToArray();
    }

    public KeyUsageResponse ReadOrMark(string gameId, string? fingerprint)
    {
        lock (gate)
        {
            var games = File.Exists(file)
                ? JsonSerializer.Deserialize<Dictionary<string, HashSet<string>>>(File.ReadAllText(file))
                    ?? throw new InvalidDataException("Ungültige Schlüsselübersicht.")
                : new();
            var used = games.GetValueOrDefault(gameId) ?? new();
            if (fingerprint == null) return new(used.ToArray(), false);
            if (!used.Add(fingerprint)) return new(used.ToArray(), true);
            games[gameId] = used;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(games));
            File.Move(file + ".tmp", file, true);
            return new(used.ToArray(), false);
        }
    }
}
