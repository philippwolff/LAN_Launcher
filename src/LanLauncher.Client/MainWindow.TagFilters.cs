using System.Net.Http.Json;
using System.Windows;
using System.Windows.Controls;
using LanLauncher.Shared;

namespace LanLauncher.Client;

public partial class MainWindow
{
    private GameInfo[] allLibraryGames = [];
    private readonly Dictionary<string, GameTags> libraryTags = new(StringComparer.OrdinalIgnoreCase);
    private bool tagFilterReady;
    private readonly Dictionary<string, (string Version, string? Parent)> libraryParents =
        new(StringComparer.OrdinalIgnoreCase);

    private string? LibraryParent(string id)
    {
        if (libraryParents.TryGetValue(id, out var cached)) return cached.Parent;
        return ModStore.Local.Get(id)?.Config.BaseGameId ?? settings.DownloadedMods.GetValueOrDefault(id)?.BaseGameId;
    }

    private async Task LoadLibraryParentsAsync(GameInfo[] games)
    {
        var ids = games.Select(g => g.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var removed in libraryParents.Keys.Where(id => !ids.Contains(id)).ToArray())
            libraryParents.Remove(removed);

        var origin = server;
        var unknown = games.Where(g => !libraryParents.TryGetValue(g.Id, out var entry) ||
            entry.Version != g.Version).ToArray();
        // Bound discovery time so a failing endpoint cannot hold up every status tick.
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(PlayerRefreshSeconds));
        foreach (var batch in unknown.Chunk(4))
        {
            if (budget.IsCancellationRequested || server != origin || !serverConnected) return;
            await Task.WhenAll(batch.Select(async game =>
            {
                try
                {
                    var config = await GetModAsync(game, budget.Token);
                    if (server == origin && serverConnected &&
                        (!libraryParents.TryGetValue(game.Id, out var current) || current.Version != game.Version))
                        libraryParents[game.Id] = (game.Version, config?.BaseGameId);
                }
                catch (Exception) { /* Retain local metadata and retry on the next library refresh. */ }
            }));
        }
    }

    private void InitializeTagFilters()
    {
        if (tagFilterReady) return;
        tagFilterReady = true;
        PlayerFilter.Items.Add("Alle Spielerzahlen");
        for (var count = 1; count <= 16; count++)
            PlayerFilter.Items.Add(count + (count == 1 ? " Spieler" : " Spieler"));
        GenreFilter.Items.Add("Alle Genres");
        foreach (var genre in GameTagOptions.Genres) GenreFilter.Items.Add(genre);
        PlayerFilter.SelectedIndex = 0;
        GenreFilter.SelectedIndex = 0;
    }

    private async Task LoadLibraryTagsAsync(GameInfo[] onlineGames)
    {
        if (server is null) return;
        foreach (var game in onlineGames)
        {
            try
            {
                using var response = await http.GetAsync(server + "/api/games/" +
                    Uri.EscapeDataString(game.Id) + "/tags");
                if (response.IsSuccessStatusCode)
                    libraryTags[game.Id] = await response.Content.ReadFromJsonAsync<GameTags>() ??
                        new GameTags([], []);
            }
            catch (Exception) { /* A temporarily unreachable tag service must not hide games. */ }
        }
    }

    private void ApplyLibraryTagFilters(string? preferredId = null)
    {
        if (!tagFilterReady) return;
        var playerCount = PlayerFilter.SelectedIndex > 0 ? PlayerFilter.SelectedIndex : 0;
        var genre = GenreFilter.SelectedIndex > 0 ? GenreFilter.SelectedItem as string : null;
        var currentId = preferredId ?? (GamesList.SelectedItem as GameInfo)?.Id;
        var visible = LibraryEntry.Group(allLibraryGames, LibraryParent).Where(game =>
        {
            if (playerCount == 0 && genre is null) return true;
            if (!libraryTags.TryGetValue(game.Id, out var tags)) return false;
            return (playerCount == 0 || tags.PlayerCounts.Contains(playerCount)) &&
                   (genre is null || tags.Genres.Contains(genre, StringComparer.OrdinalIgnoreCase));
        }).ToArray();
        updatingGames = true;
        try
        {
            GamesList.ItemsSource = visible;
            GamesList.SelectedItem = visible.FirstOrDefault(g => string.Equals(g.Id, currentId, StringComparison.OrdinalIgnoreCase));
        }
        finally { updatingGames = false; }
    }

    private void TagFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (tagFilterReady) ApplyLibraryTagFilters();
    }

    private void ResetTagFilter_Click(object sender, RoutedEventArgs e)
    {
        if (!tagFilterReady) return;
        PlayerFilter.SelectedIndex = 0;
        GenreFilter.SelectedIndex = 0;
        ApplyLibraryTagFilters();
    }
}
