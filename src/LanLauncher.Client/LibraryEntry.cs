using LanLauncher.Shared;

namespace LanLauncher.Client;

// Keep the original name and ID for search, actions, package paths and server requests.
internal sealed record LibraryEntry : GameInfo
{
    public bool IsMod { get; }

    private LibraryEntry(GameInfo game, bool isMod) : base(game) => IsMod = isMod;

    internal static IEnumerable<LibraryEntry> Group(IEnumerable<GameInfo> games,
        Func<string, string?> baseIdFor)
    {
        var ids = StringComparer.OrdinalIgnoreCase;
        var sorted = games.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(g => g.Id, ids).Select(g => (Game: g, Parent: baseIdFor(g.Id))).ToArray();
        var children = sorted.Where(row => !string.IsNullOrEmpty(row.Parent))
            .ToLookup(row => row.Parent!, row => row.Game, ids);
        var available = sorted.Select(row => row.Game.Id).ToHashSet(ids);
        var shown = new HashSet<string>(ids);

        // A hidden or missing parent must not make a mod inaccessible. Visit cycles only once.
        var roots = sorted.Where(row => row.Parent == null || !available.Contains(row.Parent));
        foreach (var row in roots.Concat(sorted))
        {
            if (!shown.Add(row.Game.Id)) continue;
            yield return new LibraryEntry(row.Game, !string.IsNullOrEmpty(row.Parent));
            var pending = new Stack<GameInfo>(children[row.Game.Id].Reverse());
            while (pending.TryPop(out var mod))
            {
                if (!shown.Add(mod.Id)) continue;
                yield return new LibraryEntry(mod, true);
                foreach (var child in children[mod.Id].Reverse()) pending.Push(child);
            }
        }
    }
}
