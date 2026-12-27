using System.Text.Json;
using LanLauncher.Shared;

namespace LanLauncher.Server;

public sealed class KeyUsageCatalog(IConfiguration configuration)
{
    private readonly object gate = new();
    private readonly string file = Path.Combine(configuration["StoragePath"] ??
        Path.Combine(AppContext.BaseDirectory, "Storage"), "key-usage.json");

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
