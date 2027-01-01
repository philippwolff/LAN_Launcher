using LanLauncher.Client.Logging;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Json;
using System.IO;
using System.Net.Http.Headers;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Threading;
using LanLauncher.Shared;

namespace LanLauncher.Client;
public partial class MainWindow : Window
{
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private const int PlayerRefreshSeconds = 5;
    private const int LibraryRefreshSeconds = 20;
    private long nextLibraryRefresh;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(PlayerRefreshSeconds) };
    private readonly string clientId = Guid.NewGuid().ToString("N");
    private string? server;
    private LauncherSettings settings = LauncherSettings.Load();
    private bool updatingGames;
    private bool serverConnected;
    private string? activeAdminKey;
    private ServerNasLogin? serverNasLogin;
    private bool connecting;
    private bool refreshInProgress;
    private int consecutiveRefreshFailures;

    private LauncherRelease? availableUpdate;
    private bool checkingUpdates;

    private async Task CheckForUpdatesAsync()
    {
        if (checkingUpdates) return;
        checkingUpdates = true;
        try
        {
            var result = await LauncherUpdateChecker.CheckAsync();
            availableUpdate = result.Available == true ? result.Release : null;
            UpdateButton.Content = availableUpdate is not null ? "Update verfügbar!" : "Updates prüfen";
            UpdateButton.ToolTip = result.Details;
            UpdateButton.FontWeight = availableUpdate is not null ? FontWeights.Bold : FontWeights.Normal;
        }
        finally { checkingUpdates = false; }
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        UpdateButton.IsEnabled = false;
        try
        {
            await CheckForUpdatesAsync();
            if (availableUpdate is null)
            {
                MessageBox.Show(this, UpdateButton.ToolTip?.ToString() ?? "Kein Update verfügbar.",
                    "Launcher-Updates", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (activeTransfers.Count > 0)
            {
                MessageBox.Show(this, "Bitte zuerst alle laufenden Downloads und Uploads abschließen.",
                    "Update zurückgestellt", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var answer = MessageBox.Show(this,
                "Neue Version: " + availableUpdate.Tag +
                "\n\nDas Update wird heruntergeladen und anschließend der Launcher neu gestartet." +
                "\nLaufende Spiele bitte vorher speichern und schließen." +
                "\n\nJetzt installieren?",
                "Launcher-Update verfügbar", MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
            StatusText.Text = "Launcher-Update wird heruntergeladen...";
            await LauncherUpdateInstaller.InstallAsync(availableUpdate, Environment.ProcessId);
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Update konnte nicht installiert werden:\n" + ex.Message,
                "Update fehlgeschlagen", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { UpdateButton.IsEnabled = true; }
    }

    private void Certificate_Click(object sender, RoutedEventArgs e)
    {
        if (connecting) { StatusText.Text = "Bitte die laufende Anmeldung abwarten."; return; }
        ShowCertificateSetup();
    }

    private void ShowCertificateSetup()
    {
        var dialog = new CertificateSetupWindow(ServerBox.Text.Trim(), settings.DarkMode) { Owner = this };
        if (dialog.ShowDialog() == true)
            StatusText.Text = "Zertifikat eingerichtet. Bitte erneut mit dem Launcher-Server verbinden.";
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var window = new SettingsWindow(settings) { Owner = this };
        if (window.ShowDialog() == true)
        {
            settings = window.Settings;
            ThemeManager.Apply(settings.DarkMode);
            StatusText.Text = "Einstellungen gespeichert.";
        }
    }
    private readonly System.Collections.Generic.HashSet<TransferProgressWindow> activeTransfers = new();
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (activeTransfers.Any(transfer => transfer.IsRegisteringUpload))
        {
            StatusText.Text = "Bitte warten, bis die laufende Upload-Registrierung abgeschlossen ist.";
            e.Cancel = true;
            return;
        }
        if (activeTransfers.Count > 0)
        {
            var answer = MessageBox.Show(
                this,
                "Es laufen noch " + activeTransfers.Count + " Upload(s) oder Download(s).\n\n" +
                "Wenn du den Launcher schließt, werden diese Übertragungen abgebrochen.\n\n" +
                "Möchtest du den Launcher wirklich schließen?",
                "Laufende Dateiübertragungen",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }
        timer.Stop();
        foreach (var transfer in activeTransfers.ToArray()) transfer.CancelTransfer();
        base.OnClosing(e);
    }
    public MainWindow()
    {
        InitializeComponent();
        if (!string.IsNullOrWhiteSpace(settings.LastSuccessfulServer))
            ServerBox.Text = settings.LastSuccessfulServer;
        try
        {
            var versionFile = Path.Combine(AppContext.BaseDirectory, "launcher-version.txt");
            var version = File.Exists(versionFile) ? File.ReadAllText(versionFile).Trim() : "";
            LauncherVersionText.Text = System.Text.RegularExpressions.Regex.IsMatch(version, @"^v[0-9]+\.[0-9]+\.[0-9]+$")
                ? version : "Entwicklungsversion";
        }
        catch (IOException) { LauncherVersionText.Text = "Version unbekannt"; }
        catch (UnauthorizedAccessException) { LauncherVersionText.Text = "Version unbekannt"; }
        timer.Tick += async (_, _) => await RefreshAsync(Environment.TickCount64 >= nextLibraryRefresh);
        ShowOfflineLibrary("Offline – lokal installierte Spiele verfügbar");
        SelectFirstGameIfNeeded();
        Loaded += async (_, _) => { ThemeManager.Apply(settings.DarkMode); await CheckForUpdatesAsync(); };
    }
    private void ConnectAsAdmin_Changed(object sender, RoutedEventArgs e)
    {
        if (LoginAdminKeyBox is null) return;
        LoginAdminKeyBox.Visibility = ConnectAsAdminBox.IsChecked == true
            ? Visibility.Visible : Visibility.Collapsed;
        if (ConnectAsAdminBox.IsChecked != true) LoginAdminKeyBox.Clear();
    }

    private async Task EnsureNasConnectedWithPromptAsync(string share, bool requireWrite,
        CancellationToken token = default, Action<string>? status = null, string origin = "NAS-Anmeldung")
    {
        using var preparation = await NasPreparation.AcquireAsync(share, requireWrite, origin, token, status);
        // A timed-out Windows call may finish later. Prevent its follow-up disconnect/reconnect
        // steps once this preparation has been abandoned by the caller.
        using var loginLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        try { await EnsureNasConnectedCoreAsync(share, requireWrite, loginLifetime.Token, preparation); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { throw new IOException(SmbAccessHelp.Explain(ex, share, write: requireWrite), ex); }
        finally { loginLifetime.Cancel(); }
    }

    private async Task EnsureNasConnectedCoreAsync(string share, bool requireWrite,
        CancellationToken token, NasPreparation preparation)
    {
        // The server password is scoped to the exact NAS target from the successful
        // HTTPS join and is never persisted in settings or Windows credentials.
        var automaticPassword = serverNasLogin?.PasswordForShare(share);
        // Reuse a Windows SMB session only when it uses the shared NAS account.
        // Do not submit a username with a null password: that produces error 1326 on many NAS devices.
        try
        {
            if (await preparation.RunAsync("Bestehenden Zugriff prüfen", () => NasShareConnection.TryReuseConnection(share, requireWrite, preparation), token, readOnly: !requireWrite))
                return;
        }
        catch (Exception ex) when (NasShareConnection.IsSessionConflict(ex))
        {
            // Obtain the shared account password before touching any existing session.
            preparation.Report("Abweichende NAS-Anmeldung erkannt; neue Zugangsdaten werden zuerst bereitgestellt.");
        }

        token.ThrowIfCancellationRequested();
        if (automaticPassword is not null)
        {
            using var automaticSecret = LogPrivacy.Protect(automaticPassword);
            try
            {
                await preparation.RunAsync("Automatische NAS-Anmeldung mit Server-Zugangsdaten", () =>
                {
                    NasShareConnection.EnsureConnected(share, requireWrite, automaticPassword,
                        preparation, token);
                    return true;
                }, token);
                return;
            }
            catch (Exception ex) when (NasShareConnection.IsCredentialError(ex))
            {
                // In automatic mode, do not show the old manual/password-cache dialog.
                throw new IOException("Automatische NAS-Anmeldung fehlgeschlagen. Bitte das hinterlegte NAS-Passwort und die Rechte auf dem Server prüfen und erneut verbinden.");
            }
        }
        var storedPassword = await preparation.RunAsync("Windows-Credential-Manager: CredRead für NAS-Konto", () => NasCredentialStore.Read(share), token);
        using var storedSecret = LogPrivacy.Protect(storedPassword);
        if (!string.IsNullOrEmpty(storedPassword))
        {
            try
            {
                await preparation.RunAsync("Mit gespeicherten NAS-Zugangsdaten verbinden", () =>
                { NasShareConnection.EnsureConnected(share, requireWrite, storedPassword, preparation, token); return true; }, token);
                return;
            }
            catch (Exception ex) when (NasShareConnection.IsCredentialError(ex))
            {
                // Stored password is stale: let the user correct it.
            }
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            preparation.Report("NAS-Anmeldung erforderlich: Zugangsdaten im Dialog eingeben (UI wartet auf Benutzereingabe)");
            var prompt = new NasCredentialsWindow(share) { Owner = this };
            using var cancelPrompt = token.Register(() => Dispatcher.BeginInvoke(() =>
            { if (prompt.IsVisible) prompt.Close(); }));
            if (prompt.ShowDialog() != true)
                throw new OperationCanceledException("NAS-Anmeldung abgebrochen.");
            token.ThrowIfCancellationRequested();
            var password = prompt.Password;
            using var enteredSecret = LogPrivacy.Protect(password);
            try
            {
                await preparation.RunAsync("Mit eingegebenen NAS-Zugangsdaten verbinden", () =>
                { NasShareConnection.EnsureConnected(share, requireWrite, password, preparation, token); return true; }, token);
                token.ThrowIfCancellationRequested();
                if (prompt.SaveInWindows)
                    await preparation.RunAsync("Windows-Credential-Manager: CredWrite für NAS-Konto", () =>
                    { NasCredentialStore.Save(share, password); return true; }, token);
                return;
            }
            catch (Exception ex) when (NasShareConnection.IsCredentialError(ex))
            {
                MessageBox.Show(this, (NasNetworkOperations.IsAuthenticationError(ex)
                    ? "NAS-Anmeldung abgelehnt: " : "Erforderliche NAS-Berechtigung fehlt: ") + ex.Message,
                    "NAS-Anmeldung", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        throw new IOException("NAS-Anmeldung nach drei Versuchen fehlgeschlagen.");
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (connecting) return;
        if (refreshInProgress || presenceGate.CurrentCount == 0) { StatusText.Text = "Bitte den laufenden Server-Abruf kurz abwarten."; return; }
        if (activeTransfers.Count > 0) { StatusText.Text = "Bitte laufende Übertragungen zuerst beenden."; return; }
        connecting = true;
        timer.Stop();
        serverConnected = false;
        presenceSession = null;
        serverNasLogin = null;
        using var logOperation = ClientLog.BeginOperation("Anmeldung");
        using var logSecret = LogPrivacy.Protect(LoginAdminKeyBox.Password);
        activeAdminKey = null;
        AdminGamesGroup.IsEnabled = false;
        try
        {
            var address = ServerBox.Text.Trim();
            if (!address.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !address.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) address = "http://" + address;
            var name = NameBox.Text.Trim();
            if (name.Length is < 2 or > 32) { StatusText.Text = "Benutzername: 2–32 Zeichen."; return; }
            // Never follow redirects with an admin key or the NAS login response.
            // TLS certificate validation uses the normal Windows trust store.
            using var loginHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
                { Timeout = TimeSpan.FromSeconds(15) };
            server = await ServerNasLogin.DiscoverHttpsAsync(loginHttp, address.TrimEnd('/'));
            ServerBox.Text = server;
            var secureLogin = new Uri(server).Scheme == Uri.UriSchemeHttps;
            string? verifiedAdminKey = null;
            if (ConnectAsAdminBox.IsChecked == true)
            {
                var suppliedKey = LoginAdminKeyBox.Password;
                if (string.IsNullOrWhiteSpace(suppliedKey))
                {
                    StatusText.Text = "Bitte den Admin-Schlüssel oben eingeben.";
                    return;
                }
                using var adminCheck = new HttpRequestMessage(HttpMethod.Get, server + "/api/admin/check");
                adminCheck.Headers.Add("X-Admin-Key", suppliedKey);
                using var adminResponse = await loginHttp.SendAsync(adminCheck);
                if (!adminResponse.IsSuccessStatusCode)
                {
                    ClientLog.Write(LogSeverity.WARN, "Anmeldung", "Server-Admin-Prüfung abgelehnt: HTTP " + (int)adminResponse.StatusCode);
                    StatusText.Text = "Admin-Anmeldung abgelehnt (HTTP " + (int)adminResponse.StatusCode + ").";
                    return;
                }
                ClientLog.Write(LogSeverity.INFO, "Anmeldung", "Server-Admin-Prüfung erfolgreich.");
                verifiedAdminKey = suppliedKey;
            }
            using var joinRequest = PresenceReporter.JsonPost(server + "/api/join", new JoinRequest(name, clientId));
            // The version header opts in to the new join response; it contains no secret.
            joinRequest.Headers.Add(ServerNasLogin.HeaderName, "1");
            if (verifiedAdminKey is not null)
                joinRequest.Headers.Add("X-Admin-Key", verifiedAdminKey);
            using var response = await loginHttp.SendAsync(joinRequest);
            if (!response.IsSuccessStatusCode)
            {
                serverConnected = false;
                timer.Stop();
                ClientLog.Write(LogSeverity.WARN, "Anmeldung", "Server-Anmeldung abgelehnt: HTTP " + (int)response.StatusCode);
                var serverMessage = await response.Content.ReadAsStringAsync();
                if (serverMessage.Length > 300) serverMessage = serverMessage[..300] + "…";
                ShowOfflineLibrary("Anmeldung fehlgeschlagen (HTTP " + (int)response.StatusCode +
                    ") – " + serverMessage + " – lokale Spiele verfügbar");
                return;
            }
            serverNasLogin = await ServerNasLogin.ReadAsync(response, secureLogin &&
                response.RequestMessage?.RequestUri?.Scheme == Uri.UriSchemeHttps);
            ClientLog.Write(LogSeverity.INFO, "Server", "Server-Anmeldung erfolgreich; Rolle=" + (verifiedAdminKey is null ? "Benutzer" : "Admin"));
            libraryParents.Clear();
            serverConnected = true;
            activeAdminKey = verifiedAdminKey;
            presenceSession = new PresenceSession(server, name, clientId, verifiedAdminKey);
            AdminGamesGroup.IsEnabled = activeAdminKey is not null;
            settings.LastSuccessfulServer = server;
            settings.Save();
            string? nasWarning = null;
            try
            {
                var capabilities = await ServerTransferResolver.DetectAsync(http, server);
                if (capabilities.DownloadMode == "smb" && !string.IsNullOrWhiteSpace(capabilities.SmbShare))
                {
                    var share = capabilities.SmbShare;
                    await EnsureNasConnectedWithPromptAsync(share, requireWrite: false, origin: "Server-Anmeldung");
                }
            }
            catch (Exception ex)
            {
                // Keep server login active even if the optional NAS share cannot be mounted.
                ClientLog.Write(LogSeverity.WARN, "NAS", "NAS-Anmeldung fehlgeschlagen; Server-Anmeldung bleibt bestehen.", ex);
                nasWarning = ex.Message;
            }
            StatusText.Text = nasWarning is null
                ? "Verbunden als " + name + " – NAS-Verbindung geprüft"
                : "Verbunden als " + name + " – NAS: " + nasWarning;
            if (nasWarning is not null)
                MessageBox.Show(this, nasWarning, "NAS-Verbindung nicht verfügbar",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            timer.Start();
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ClientLog.Write(LogSeverity.ERROR, "Server", "Server-Verbindung fehlgeschlagen.", ex);
            serverConnected = false;
            presenceSession = null;
            serverNasLogin = null;
            timer.Stop();
            var hint = server?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true
                ? " HTTPS-Zertifikat und Port prüfen; kein Rückfall auf HTTP." : "";
            ShowOfflineLibrary("Server nicht erreichbar – Offline-Modus: " + ex.Message + hint);
            if (server?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true &&
                ex is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError })
            {
                if (MessageBox.Show(this,
                    "Die sichere HTTPS-Verbindung konnte nicht hergestellt werden. Ist die CA deines LAN-Servers noch nicht installiert? " +
                    "Du kannst den Zertifikatsdialog öffnen; die Prüfung von Servername und Zertifikat bleibt aktiv.",
                    "HTTPS-Zertifikat", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
                    ShowCertificateSetup();
            }
        }
        finally { connecting = false; }
    }
    private async Task RefreshAsync(bool refreshLibrary = true)
    {
        if (server is null || !serverConnected || refreshInProgress) return;
        refreshInProgress = true;
        try
        {
            // Presence is independent of the catalog: a failed heartbeat must not
            // suppress the player list or library when the server can still serve them.
            string? presenceWarning = null;
            try { await UpdatePresenceAsync(); }
            catch (Exception ex)
            {
                ClientLog.Write(LogSeverity.WARN, "Server", "Statusabruf (POST /api/status) fehlgeschlagen; Bibliotheksabruf läuft weiter.", ex);
                presenceWarning = ex is OperationCanceledException ? "Zeitüberschreitung" : ex.Message;
            }
            var players = await http.GetFromJsonAsync<PlayerInfo[]>(server + "/api/players") ?? [];
            if (refreshLibrary)
            {
                var started = Environment.TickCount64;
                using var gamesRequest = new HttpRequestMessage(HttpMethod.Get, server + "/api/games");
                gamesRequest.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true, NoStore = true };
                using var gamesResponse = await http.SendAsync(gamesRequest);
                gamesResponse.EnsureSuccessStatusCode();
                var games = await gamesResponse.Content.ReadFromJsonAsync<GameInfo[]>() ?? [];
                RefreshUploadBaseGames(games);
                updatingGames = true;
                try
                {
                    InitializeTagFilters();
                    allLibraryGames = LocalGameLibrary.Merge(games, settings);
                    await Task.WhenAll(LoadLibraryTagsAsync(games), LoadLibraryParentsAsync(games));
                    ApplyLibraryTagFilters((GamesList.SelectedItem as GameInfo)?.Id ?? settings.LastOpenedGameId);
                    SelectFirstGameIfNeeded();
                }
                finally { updatingGames = false; }
                nextLibraryRefresh = started + LibraryRefreshSeconds * 1000;
            }
            var gameNames = allLibraryGames.Concat(settings.KnownGames.Values)
                .GroupBy(g => g.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Name, StringComparer.OrdinalIgnoreCase);
            PlayersList.ItemsSource = players.Select(p =>
                p.Name + (string.Equals(p.Role, "Admin", StringComparison.OrdinalIgnoreCase) ? " (Admin)" : "") + " — " + (p.Status == "Im Spiel" && p.GameId is not null
                    ? "Spielt: " + (gameNames.TryGetValue(p.GameId, out var title) ? title : p.GameId)
                    : "Online")).ToArray();
            consecutiveRefreshFailures = 0;
            StatusText.Text = "Verbunden — " + players.Length + " Spieler online" +
                (presenceWarning is null ? "" : " — eigener Status unbestätigt: " + presenceWarning);
        }
        catch (Exception ex)
        {
            ClientLog.Write(LogSeverity.WARN, "Server", "Server-Abfrage vorübergehend fehlgeschlagen.", ex);
            consecutiveRefreshFailures++;
            StatusText.Text = "Verbindung vorübergehend gestört (Versuch " + consecutiveRefreshFailures + ") – erneuter Abruf folgt: " + ex.Message;
            // Keep the last known library and retry on the next timer tick.
        }
        finally { refreshInProgress = false; }
    }
    private bool IsGameInstalled(GameInfo game)
    {
        if (ModStore.Local.Exists(game.Id)) return true;
        if (settings.InstalledExecutables.TryGetValue(game.Id, out var exe) &&
            !string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
            return true;
        var folder = GameExecutableFinder.GetInstallFolder(settings.InstallDirectory, game.Name);
        if (GameExecutableFinder.FindBest(folder, game.Name) is not null) return true;
        return settings.AdditionalExecutables.TryGetValue(game.Id, out var extras) &&
            extras.Any(x => File.Exists(x.ExecutablePath));
    }

    private void UpdateSelectedGameActions()
    {
        var installed = GamesList.SelectedItem is GameInfo game && IsGameInstalled(game);
        ActionStartButton.IsEnabled = installed && GamesList.SelectedItem is GameInfo selected &&
            ModStore.Local.Get(selected.Id)?.Config.LaunchMode != "Manual";
        ActionUninstallButton.IsEnabled = installed;
    }

    private void SelectFirstGameIfNeeded()
    {
        if (GamesList.SelectedItem is not GameInfo && GamesList.Items.Count > 0)
            GamesList.SelectedIndex = 0;
        if (GamesList.SelectedItem is GameInfo selected)
            SelectedGameTitle.Text = selected.Name + " (Version " + selected.Version + ")";
        else
            SelectedGameTitle.Text = "Kein Spiel ausgewählt";
        UpdateSelectedGameActions();
        _ = LoadSelectedGameStartNoticeAsync();
        _ = LoadSelectedGameTestStatusAsync();
    }

    private void RunSelectedGameAction(GameActionsWindow.GameAction action)
    {
        if (GamesList.SelectedItem is GameInfo game)
        {
            if (action is GameActionsWindow.GameAction.Start or GameActionsWindow.GameAction.Uninstall && !IsGameInstalled(game)) return;
            OpenGameActions(game, action);
        }
    }
    private async void HideGame_Click(object sender, RoutedEventArgs e)
    {
        if (GamesList.SelectedItem is not GameInfo game) return;
        if (MessageBox.Show(this,
                "Den Bibliothekseintrag \"" + game.Name + "\" ausblenden?\n\n" +
                "Das Spiel und seine Dateien werden nicht gelöscht. Du kannst den Eintrag jederzeit wiederherstellen.",
                "Spiel ausblenden", MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;
        settings.HiddenGameIds.Add(game.Id);
        settings.Save();
        if (serverConnected) await RefreshAsync();
        else ShowOfflineLibrary("Eintrag ausgeblendet");
        StatusText.Text = "Ausgeblendet: " + game.Name;
    }

    private async void RestoreHiddenGames_Click(object sender, RoutedEventArgs e)
    {
        if (settings.HiddenGameIds.Count == 0)
        {
            MessageBox.Show(this, "Es sind keine Spiele ausgeblendet.",
                "Ausgeblendete Spiele", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var names = settings.HiddenGameIds.Select(id =>
            settings.KnownGames.TryGetValue(id, out var game) ? game.Name : id);
        if (MessageBox.Show(this,
                "Folgende Einträge wieder einblenden?\n\n" +
                string.Join("\n", names) +
                "\n\nEs werden keine Dateien verändert.",
                "Ausgeblendete Spiele", MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;
        settings.HiddenGameIds.Clear();
        settings.Save();
        if (serverConnected) await RefreshAsync();
        else ShowOfflineLibrary("Alle ausgeblendeten Einträge wiederhergestellt");
    }

    private void ActionStart_Click(object sender, RoutedEventArgs e) => RunSelectedGameAction(GameActionsWindow.GameAction.Start);
    private void ActionInstall_Click(object sender, RoutedEventArgs e) => RunSelectedGameAction(GameActionsWindow.GameAction.Install);
    private void ActionLocalInstall_Click(object sender, RoutedEventArgs e) => RunSelectedGameAction(GameActionsWindow.GameAction.LocalInstall);
    private void ActionDownload_Click(object sender, RoutedEventArgs e) => RunSelectedGameAction(GameActionsWindow.GameAction.Download);
    private void ActionUninstall_Click(object sender, RoutedEventArgs e) => RunSelectedGameAction(GameActionsWindow.GameAction.Uninstall);
    private void ActionSettings_Click(object sender, RoutedEventArgs e) => RunSelectedGameAction(GameActionsWindow.GameAction.Settings);
    private void ActionDelete_Click(object sender, RoutedEventArgs e) => RunSelectedGameAction(GameActionsWindow.GameAction.Delete);
    private void ActionMod_Click(object sender, RoutedEventArgs e) => RunSelectedGameAction(GameActionsWindow.GameAction.Mod);
    private void ActionNotice_Click(object sender, RoutedEventArgs e) => RunSelectedGameAction(GameActionsWindow.GameAction.Notice);
    private void ActionTags_Click(object sender, RoutedEventArgs e) => RunSelectedGameAction(GameActionsWindow.GameAction.Tags);

    private void GamesList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (updatingGames || GamesList.SelectedItem is not GameInfo game) return;
        SelectedGameTitle.Text = game.Name + " (Version " + game.Version + ")";
        UpdateSelectedGameActions();
        _ = LoadSelectedGameStartNoticeAsync();
    }

    private sealed record GameTestDisplay(bool Tested, string? OperatingSystem);

    private async Task LoadSelectedGameTestStatusAsync()
    {
        var game = GamesList.SelectedItem as GameInfo;
        if (game is null) { SelectedGameTestStatus.Text = "Kein Spiel ausgewählt."; return; }
        if (!serverConnected || string.IsNullOrWhiteSpace(server))
        {
            SelectedGameTestStatus.Text = "Teststatus ohne Serververbindung nicht verfügbar.";
            return;
        }
        var id = game.Id;
        SelectedGameTestStatus.Text = "Teststatus wird geladen...";
        try
        {
            var info = await http.GetFromJsonAsync<GameTestDisplay>(
                server + "/api/games/" + Uri.EscapeDataString(id) + "/test-status");
            if ((GamesList.SelectedItem as GameInfo)?.Id != id) return;
            SelectedGameTestStatus.Text = info?.Tested == true
                ? "Getestet – Betriebssystem: " + info.OperatingSystem
                : "Noch nicht als getestet markiert.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            if ((GamesList.SelectedItem as GameInfo)?.Id == id)
                SelectedGameTestStatus.Text = "Teststatus konnte nicht geladen werden.";
        }
    }

    private async void ActionTestStatus_Click(object sender, RoutedEventArgs e)
    {
        if (GamesList.SelectedItem is not GameInfo game || !serverConnected || string.IsNullOrWhiteSpace(server))
        {
            MessageBox.Show(this, "Bitte zuerst mit dem Server verbinden.", "Spieltest");
            return;
        }
        if (string.IsNullOrWhiteSpace(activeAdminKey))
        {
            MessageBox.Show(this, "Bitte den Admin-Schlüssel eingeben.", "Spieltest");
            return;
        }
        try
        {
            var url = "/api/games/" + Uri.EscapeDataString(game.Id) + "/test-status";
            var current = await http.GetFromJsonAsync<GameTestDisplay>(server + url);
            var dialog = new GameTestWindow(current?.Tested == true,
                current?.OperatingSystem ?? System.Runtime.InteropServices.RuntimeInformation.OSDescription)
            { Owner = this };
            if (dialog.ShowDialog() != true) return;
            using var request = AdminRequest(HttpMethod.Put,
                "/api/admin/games/" + Uri.EscapeDataString(game.Id) + "/test-status");
            request.Content = JsonContent.Create(new GameTestDisplay(dialog.Tested, dialog.OperatingSystem));
            using var response = await http.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                MessageBox.Show(this, "Teststatus konnte nicht gespeichert werden: " +
                    await response.Content.ReadAsStringAsync(), "Spieltest");
                return;
            }
            await LoadSelectedGameTestStatusAsync();
            StatusText.Text = "Teststatus für " + game.Name + " gespeichert.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Spieltest");
        }
    }

    private sealed record GameNoticeDisplay(string? Text);

    private async Task LoadSelectedGameStartNoticeAsync()
    {
        var game = GamesList.SelectedItem as GameInfo;
        if (game is null)
        {
            SelectedGameStartNotice.Text = "Kein Spiel ausgewählt.";
            return;
        }
        if (!serverConnected || string.IsNullOrWhiteSpace(server))
        {
            SelectedGameStartNotice.Text = "Starthinweise sind ohne Serververbindung nicht verfügbar.";
            return;
        }
        var selectedId = game.Id;
        SelectedGameStartNotice.Text = "Starthinweise werden geladen...";
        try
        {
            var notice = await http.GetFromJsonAsync<GameNoticeDisplay>(
                server + "/api/games/" + Uri.EscapeDataString(selectedId) + "/start-notice");
            if ((GamesList.SelectedItem as GameInfo)?.Id != selectedId) return;
            SelectedGameStartNotice.Text = string.IsNullOrWhiteSpace(notice?.Text)
                ? "Für dieses Spiel sind keine Starthinweise hinterlegt."
                : notice.Text;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            if ((GamesList.SelectedItem as GameInfo)?.Id == selectedId)
                SelectedGameStartNotice.Text = "Starthinweise konnten nicht geladen werden.";
        }
    }

    private void GamesList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.OriginalSource is System.Windows.DependencyObject source &&
            System.Windows.Controls.ItemsControl.ContainerFromElement(GamesList, source)
                is System.Windows.Controls.ListBoxItem &&
            GamesList.SelectedItem is GameInfo game)
        {
            StartGame(game);
            e.Handled = true;
        }
    }

    private async void OpenGameActions(GameInfo game, GameActionsWindow.GameAction? directAction = null)
    {
        settings.LastOpenedGameId = game.Id;
        try { settings.Save(); }
        catch (Exception ex) { StatusText.Text = "Spielauswahl konnte nicht gespeichert werden: " + ex.Message; }
        var popup = new GameActionsWindow(game) { Owner = this };
        var hasInstalledExe = settings.InstalledExecutables.TryGetValue(game.Id, out var installedExe)
            && !string.IsNullOrWhiteSpace(installedExe) && File.Exists(installedExe);
        if (!hasInstalledExe)
        {
            var gameFolder = GameExecutableFinder.GetInstallFolder(settings.InstallDirectory, game.Name);
            hasInstalledExe = GameExecutableFinder.FindBest(gameFolder, game.Name) is not null;
        }
        ModConfiguration? modDetails = null;
        if (serverConnected && !GameDisplayNameConverter.LocalOnlyIds.Contains(game.Id))
        {
            try
            {
                modDetails = await GetModAsync(game);
                var previous = LibraryParent(game.Id);
                libraryParents[game.Id] = (game.Version, modDetails?.BaseGameId);
                if (!string.Equals(previous, modDetails?.BaseGameId, StringComparison.OrdinalIgnoreCase))
                    ApplyLibraryTagFilters();
            }
            catch (Exception) { /* Keep the last known grouping when metadata is unavailable. */ }
        }
        var localMod = ModStore.Local.Get(game.Id);
        if (localMod != null) hasInstalledExe = true;
        else if (modDetails is { LaunchMode: "Own", InstallMode: "Installer", Target: "Game", TargetPath: "" })
        {
            var baseFolder = FindBaseGameFolder(modDetails);
            var modExe = baseFolder is null ? null : ResolveWithin(baseFolder, modDetails.LauncherExe);
            hasInstalledExe = modExe is not null && File.Exists(modExe);
            if (hasInstalledExe && !settings.InstalledExecutables.ContainsKey(game.Id))
            {
                settings.InstalledExecutables[game.Id] = modExe!;
                settings.Save();
            }
        }
        popup.SetInstalled(hasInstalledExe, localMod?.Config.LaunchMode != "Manual");
        popup.SetOffline(!serverConnected);
        popup.SetDownloaded(TryGetDownloadedPackage(game, out _));
        if (serverConnected && server is not null && !GameDisplayNameConverter.LocalOnlyIds.Contains(game.Id))
        {
            try
            {
                var tags = await http.GetFromJsonAsync<GameTags>(server + "/api/games/" + Uri.EscapeDataString(game.Id) + "/tags");
                if (tags is not null) popup.ShowTags(tags);
            }
            catch (Exception) { /* Old server versions may not support tags yet. */ }
        }
        if (directAction is null && popup.ShowDialog() != true) return;
        var selectedAction = directAction ?? popup.SelectedAction;
        if (serverConnected && GameDisplayNameConverter.LocalOnlyIds.Contains(game.Id) &&
            (selectedAction == GameActionsWindow.GameAction.Install ||
             selectedAction == GameActionsWindow.GameAction.LocalInstall ||
             selectedAction == GameActionsWindow.GameAction.Download ||
             selectedAction == GameActionsWindow.GameAction.Delete))
        {
            MessageBox.Show(this, "Das Spiel ist nur lokal verfügbar und nicht mehr auf dem Server.",
                "Nur lokal verfügbar", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        switch (selectedAction)
        {
            case GameActionsWindow.GameAction.Start:
                StartGame(game);
                break;
            case GameActionsWindow.GameAction.Install:
                Install_Click(GamesList, new RoutedEventArgs());
                break;
            case GameActionsWindow.GameAction.LocalInstall:
                InstallLocalPackage(game);
                break;
            case GameActionsWindow.GameAction.Download:
                DownloadPackage(modDetails);
                break;
            case GameActionsWindow.GameAction.Delete:
                DeleteGame_Click(GamesList, new RoutedEventArgs());
                break;
            case GameActionsWindow.GameAction.Notice:
                EditStartNotice(game);
                break;
            case GameActionsWindow.GameAction.Mod:
                EditMod(game);
                break;
            case GameActionsWindow.GameAction.Tags:
                EditTags(game);
                break;
            case GameActionsWindow.GameAction.Settings:
                OpenGameSettings(game);
                break;
            case GameActionsWindow.GameAction.Uninstall:
                try
                {
                    if (localMod != null) await RemoveModAsync(game, localMod);
                    else if (modDetails != null || settings.DownloadedMods.ContainsKey(game.Id) ||
                             (serverConnected && await GetModAsync(game) != null))
                        MessageBox.Show(this, "Bitte den offiziellen Mod-Deinstaller verwenden. Für diese Installation fehlt ein Dateiverzeichnis.");
                    else if (settings.SharesInstallationFolder(game, id =>
                                 ModStore.Local.Exists(id) || settings.DownloadedMods.ContainsKey(id) || LibraryParent(id) != null))
                        MessageBox.Show(this, "Ein weiterer Eintrag verwendet diesen Installationsordner. Bitte die Zuordnung prüfen. Es wurden keine Dateien gelöscht.",
                            "Gemeinsamer Installationsordner", MessageBoxButton.OK, MessageBoxImage.Warning);
                    else UninstallGame(game);
                }
                catch (Exception ex) { StatusText.Text = "Deinstallation fehlgeschlagen: " + ex.Message; }
                break;
        }
    }

    private void UninstallGame(GameInfo game)
    {
        var folder = GameExecutableFinder.GetInstallFolder(settings.InstallDirectory, game.Name);
        settings.InstalledExecutables.TryGetValue(game.Id, out var executable);
        var existingExe = !string.IsNullOrWhiteSpace(executable) && File.Exists(executable)
            ? executable : null;
        var root = Directory.Exists(folder) ? folder
            : existingExe is not null ? Path.GetDirectoryName(existingExe)! : folder;

        // Prefer the vendor's own uninstaller for EXE-based installations.
        var uninstallers = new List<string>();
        if (Directory.Exists(root))
        {
            try
            {
                uninstallers.AddRange(Directory.EnumerateFiles(root, "*.exe",
                    SearchOption.TopDirectoryOnly).Where(file =>
                    {
                        var name = Path.GetFileName(file);
                        return name.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
                            name.StartsWith("uninstall", StringComparison.OrdinalIgnoreCase);
                    }));
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }
        if (uninstallers.Count > 0)
        {
            var uninstaller = uninstallers.OrderBy(x => x).First();
            var window = new UninstallProgressWindow(game.Name,
                "Der offizielle Deinstallationsassistent wird gestartet. " +
                "Er entscheidet, welche Dateien entfernt werden. Der NAS-Katalog bleibt unverändert.\n" +
                uninstaller, null, uninstaller, () => { }) { Owner = this };
            window.ShowDialog();
            UpdateSelectedGameActions();
            return;
        }

        // Never delete a game installed outside the launcher's dedicated folder.
        var expected = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
        var installRoot = Path.GetFullPath(settings.InstallDirectory)
            .TrimEnd(Path.DirectorySeparatorChar);
        if (!Directory.Exists(folder) ||
            !expected.StartsWith(installRoot + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this,
                "Kein vom Launcher verwalteter Installationsordner gefunden.\n\n" +
                "Bitte das Spiel über Windows Einstellungen > Apps > Installierte Apps deinstallieren.\n" +
                "Es wurden keine Dateien gelöscht.",
                "Spiel deinstallieren", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (settings.InstallerTypes.ContainsKey(game.Id))
        {
            MessageBox.Show(this,
                "Für dieses Spiel wurde ein EXE-Installer verwendet, aber kein Deinstallationsprogramm gefunden.\n\n" +
                "Bitte unter Windows Einstellungen > Apps > Installierte Apps deinstallieren.\n" +
                "Der Launcher löscht hier keine Dateien, um die Installation nicht zu beschädigen.",
                "Deinstallationsprogramm fehlt", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var progressWindow = new UninstallProgressWindow(game.Name,
            "Der lokale Spielordner wird vollständig gelöscht. Dies kann Spielstände und " +
            "eigene Dateien im Ordner betreffen. Das Spielpaket auf dem NAS bleibt erhalten.\n" +
            folder, folder, null, () =>
            {
                settings.InstalledExecutables.Remove(game.Id);
                settings.Save();
                StatusText.Text = "Spiel lokal deinstalliert: " + game.Name;
                UpdateSelectedGameActions();
            }) { Owner = this };
        progressWindow.ShowDialog();
    }

    private async void OpenGameSettings(GameInfo game)
    {
        var window = new GameSettingsWindow(game, settings) { Owner = this };
        if (window.ShowDialog() != true) return;
        if (string.IsNullOrWhiteSpace(window.ExecutablePath))
            settings.InstalledExecutables.Remove(game.Id);
        else
            settings.InstalledExecutables[game.Id] = window.ExecutablePath;
        if (window.AdditionalExecutables.Count == 0)
            settings.AdditionalExecutables.Remove(game.Id);
        else
            settings.AdditionalExecutables[game.Id] = window.AdditionalExecutables.ToList();
        foreach (var path in settings.CompatibilityModes.Keys.ToArray())
            if (window.CompatibilityModes.ContainsKey(path) || path == window.ExecutablePath ||
                window.AdditionalExecutables.Any(x => x.ExecutablePath == path))
                settings.CompatibilityModes.Remove(path);
        foreach (var entry in window.CompatibilityModes)
            settings.CompatibilityModes[entry.Key] = entry.Value;
        UpdateSelectedGameActions();
        try
        {
            settings.Save();
            await UploadLaunchPathAsync(game, window.ExecutablePath);
            StatusText.Text = "Spieleinstellungen gespeichert: " + game.Name;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Spieleinstellungen konnten nicht gespeichert werden: " + ex.Message;
        }
    }

    private async void StartGame(GameInfo game)
    {
        if (ModStore.Local.Get(game.Id) is { } mod)
        {
            if (mod.Config.LaunchMode == "Manual")
            {
                StatusText.Text = "Diesen Mod im Hauptspiel manuell aktivieren.";
                return;
            }
            var modExe = ModExecutable(mod);
            if (!File.Exists(modExe))
            {
                StatusText.Text = "Start-EXE fehlt. Bitte Mod und Hauptspiel prüfen.";
                return;
            }
            await LaunchAsync(game, modExe, mod);
            return;
        }
        var serverPaths = serverConnected ? await GetServerLaunchOptionsAsync(game) : new List<string>();
        var gameFolder = GameExecutableFinder.GetInstallFolder(settings.InstallDirectory, game.Name);
        var serverChoices = serverPaths.Select(path => new
        {
            Label = Path.GetFileNameWithoutExtension(path),
            FullPath = Path.GetFullPath(Path.Combine(gameFolder, path))
        }).Where(x => x.FullPath.StartsWith(Path.GetFullPath(gameFolder) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase) && File.Exists(x.FullPath))
          .Select(x => new GameLaunchOption(x.Label, x.FullPath)).ToList();
        settings.InstalledExecutables.TryGetValue(game.Id, out var executable);
        if (serverChoices.Count == 0 && (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable)))
        {
            var installFolder = GameExecutableFinder.GetInstallFolder(settings.InstallDirectory, game.Name);
            var detected = (serverConnected ? await GetServerLaunchExecutableAsync(game, installFolder) : null)
                ?? GameExecutableFinder.FindBest(installFolder, game.Name);
            if (detected is not null)
            {
                var confirmation = MessageBox.Show(this,
                    "Mögliche Spiel-EXE automatisch gefunden:\n" + detected +
                    "\n\nSoll diese Datei zum Starten verwendet werden?",
                    "Spiel-EXE erkannt", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (confirmation == MessageBoxResult.Yes)
                {
                    executable = detected;
                    settings.InstalledExecutables[game.Id] = executable;
                    settings.Save();
                }
            }
            if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
            {
                var selection = MessageBox.Show(this,
                    "Keine eindeutige Spiel-EXE gefunden.\n\n" +
                    "Möchtest du die ausführbare Datei manuell auswählen?\n" +
                    "Der Dateidialog öffnet sich im Installationsordner:\n" + installFolder,
                    "Spielstart einrichten", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (selection != MessageBoxResult.Yes) return;
                var picker = new OpenFileDialog
                {
                    Title = "Spiel-EXE auswählen",
                    Filter = "Anwendungen (*.exe)|*.exe",
                    CheckFileExists = true,
                    InitialDirectory = Directory.Exists(installFolder) ? installFolder : settings.InstallDirectory
                };
                if (picker.ShowDialog(this) != true) return;
                executable = picker.FileName;
                settings.InstalledExecutables[game.Id] = executable;
                settings.Save();
            }
        }
        var launchOptions = new List<GameLaunchOption>();
        if (serverChoices.Count > 0)
            launchOptions.AddRange(serverChoices);
        else if (!string.IsNullOrWhiteSpace(executable) && File.Exists(executable))
            launchOptions.Add(new GameLaunchOption("Hauptspiel", executable));
        if (settings.AdditionalExecutables.TryGetValue(game.Id, out var extras))
            launchOptions.AddRange(extras.Where(x => File.Exists(x.ExecutablePath)));
        if (launchOptions.Count == 0)
        {
            StatusText.Text = "Keine gültige Spiel-EXE vorhanden.";
            return;
        }
        if (launchOptions.Count > 1)
        {
            var picker = new GameLaunchPicker(game.Name, launchOptions) { Owner = this };
            if (picker.ShowDialog() != true || picker.SelectedOption is null) return;
            executable = picker.SelectedOption.ExecutablePath;
        }
        else executable = launchOptions[0].ExecutablePath;
        await LaunchAsync(game, executable, null);
    }

    private async Task LaunchAsync(GameInfo game, string executable, ModStore.Installed? mod)
    {
        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo(executable)
            {
                UseShellExecute = !settings.CompatibilityModes.ContainsKey(executable),
                WorkingDirectory = Path.GetDirectoryName(executable)!
            };
            if (settings.CompatibilityModes.TryGetValue(executable, out var compatibilityMode) &&
                !string.IsNullOrWhiteSpace(compatibilityMode))
                startInfo.Environment["__COMPAT_LAYER"] = compatibilityMode;
            ModStore.Local.PrepareLaunch(game.Id);
            System.Diagnostics.Process? process;
            try { process = System.Diagnostics.Process.Start(startInfo); }
            catch
            {
                if (mod != null) ModStore.Local.Restore(mod.Config.BaseGameId, game.Id);
                throw;
            }
            TrackGameProcess(process, game.Id);
            StatusText.Text = "Spiel gestartet: " + game.Name;
            if (serverConnected) await ShowGameStartNoticeAsync(game);
        }
        catch (Exception ex) { StatusText.Text = "Spielstart fehlgeschlagen: " + ex.Message; }
    }

    private sealed record ServerLaunchPath(string Path);

    private async Task<List<string>> GetServerLaunchOptionsAsync(GameInfo game)
    {
        if (server is null) return [];
        try
        {
            var result = await http.GetFromJsonAsync<ServerLaunchOptions>(
                server + "/api/games/" + Uri.EscapeDataString(game.Id) + "/launch-options");
            return result?.Paths?.Where(p => !string.IsNullOrWhiteSpace(p) &&
                !Path.IsPathRooted(p) &&
                !p.Split(new[] { '/', (char)92 }).Any(part => part is "." or ".." or "") &&
                p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).Take(2).ToList() ?? [];
        }
        catch (HttpRequestException) { return []; }
        catch (System.Text.Json.JsonException) { return []; }
    }

    private sealed record ServerLaunchOptions(string[] Paths);

    private async Task<string?> GetServerLaunchExecutableAsync(GameInfo game, string folder)
    {
        if (server is null) return null;
        try
        {
            var info = await http.GetFromJsonAsync<ServerLaunchPath>(
                server + "/api/games/" + Uri.EscapeDataString(game.Id) + "/launch-path");
            if (info is null || string.IsNullOrWhiteSpace(info.Path) || Path.IsPathRooted(info.Path))
                return null;
            var fullFolder = Path.GetFullPath(folder);
            var fullPath = Path.GetFullPath(Path.Combine(fullFolder, info.Path));
            if (!fullPath.StartsWith(fullFolder + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase)) return null;
            return File.Exists(fullPath) ? fullPath : null;
        }
        catch (HttpRequestException) { return null; }
        catch (System.Text.Json.JsonException) { return null; }
        catch (ArgumentException) { return null; }
    }

    private async Task UploadLaunchPathAsync(GameInfo game, string executable)
    {
        if (server is null || string.IsNullOrWhiteSpace(executable) ||
            string.IsNullOrWhiteSpace(activeAdminKey)) return;
        var folder = GameExecutableFinder.GetInstallFolder(settings.InstallDirectory, game.Name);
        var relative = Path.GetRelativePath(folder, executable);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar)) return;
        using var request = AdminRequest(HttpMethod.Put,
            "/api/admin/games/" + Uri.EscapeDataString(game.Id) + "/launch-path");
        request.Content = JsonContent.Create(new ServerLaunchPath(relative));
        using var response = await http.SendAsync(request);
        if (!response.IsSuccessStatusCode)
            StatusText.Text = "Lokaler EXE-Pfad gespeichert; Server-Speicherung nicht möglich: " + response.StatusCode;
    }

    private HttpRequestMessage AdminRequest(HttpMethod method, string endpoint)
    {
        var request = new HttpRequestMessage(method, server + endpoint);
        request.Headers.Add("X-Admin-Key", activeAdminKey ?? "");
        return request;
    }
    private async void Inbox_Click(object sender, RoutedEventArgs e)
    {
        if (server is null) { StatusText.Text = "Zuerst verbinden."; return; }
        try
        {
            using var request = AdminRequest(HttpMethod.Get, "/api/admin/inbox");
            using var response = await http.SendAsync(request);
            if (!response.IsSuccessStatusCode) { StatusText.Text = "Admin-Zugriff verweigert: " + response.StatusCode; return; }
            InboxFiles.ItemsSource = await response.Content.ReadFromJsonAsync<string[]>() ?? [];
            StatusText.Text = "Server-Inbox aktualisiert.";
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }
    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        if (server is null || InboxFiles.SelectedItem is not string file) { StatusText.Text = "Verbinden und Datei aus der Inbox wählen."; return; }
        try
        {
            using var request = AdminRequest(HttpMethod.Post, "/api/admin/import");
            request.Content = JsonContent.Create(new { fileName = file, name = GameNameBox.Text, version = GameVersionBox.Text, description = "" });
            var importTags = pendingTags;
            pendingTags = new([], []);
            using var response = await http.SendAsync(request);
            StatusText.Text = response.IsSuccessStatusCode ? "Spiel importiert." : "Import fehlgeschlagen: " + await response.Content.ReadAsStringAsync();
            if (response.IsSuccessStatusCode)
            {
                var imported = await response.Content.ReadFromJsonAsync<GameInfo>();
                if (imported is not null) await SaveTagsAsync(imported.Id, importTags);
                await RefreshAsync();
            }
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }
    private void UploadAsMod_Changed(object sender, RoutedEventArgs e)
    {
        if (UploadBaseGameBox is not null)
            UploadBaseGameBox.IsEnabled = UploadAsModBox.IsChecked == true;
    }

    private void RefreshUploadBaseGames(GameInfo[] games)
    {
        var selectedId = (UploadBaseGameBox.SelectedItem as GameInfo)?.Id;
        UploadBaseGameBox.ItemsSource = games.OrderBy(g => g.Name).ToArray();
        UploadBaseGameBox.SelectedItem = games.FirstOrDefault(g => g.Id == selectedId);
    }

    private async void Upload_Click(object sender, RoutedEventArgs e)
    {
        using var logOperation = ClientLog.BeginOperation("Upload");
        using var logSecret = LogPrivacy.Protect(activeAdminKey);
        if (server is null || connecting) { StatusText.Text = "Zuerst verbinden."; return; }
        if (string.IsNullOrWhiteSpace(activeAdminKey))
        { StatusText.Text = "Upload benötigt einen Admin-Schlüssel."; return; }
        if (string.IsNullOrWhiteSpace(GameNameBox.Text) || string.IsNullOrWhiteSpace(GameVersionBox.Text))
        { StatusText.Text = "Bitte Spielname und Version eingeben."; return; }
        // Capture the connection and the whole form before the first asynchronous operation.
        var uploadServer = server;
        var uploadKey = activeAdminKey;
        var name = GameNameBox.Text;
        var version = GameVersionBox.Text;
        var tags = pendingTags;
        HttpRequestMessage Request(HttpMethod method, string path)
        {
            var request = new HttpRequestMessage(method, uploadServer + path);
            request.Headers.Add("X-Admin-Key", uploadKey);
            return request;
        }

        ModConfiguration? modConfiguration = null;
        if (UploadAsModBox.IsChecked == true)
        {
            if (UploadBaseGameBox.SelectedItem is not GameInfo baseGame)
            {
                MessageBox.Show(this, "Bitte zuerst das Hauptspiel für den Mod auswählen.", "Mod hochladen");
                return;
            }
            var modDialog = new ModSettingsWindow(
                (UploadBaseGameBox.ItemsSource as IEnumerable<GameInfo> ?? []).ToArray(),
                null, baseGame.Id) { Owner = this };
            if (modDialog.ShowDialog() != true) return;
            modConfiguration = modDialog.Configuration;
            if (modConfiguration is null) return;
        }
        var dialog = new OpenFileDialog { Filter = "Spielepakete (*.zip;*.exe)|*.zip;*.exe" };
        if (dialog.ShowDialog() != true) return;
        var job = new UploadJob(dialog.FileName, name, version, tags, modConfiguration);
        // Tags belong to this upload now, not to whichever upload finishes next.
        pendingTags = new([], []);
        var popup = new TransferProgressWindow("Upload: " + job.Title + " – " + Path.GetFileName(job.FilePath))
        {
            Owner = this, Title = "Upload: " + job.Title, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        // Leave the form available and offset new windows so their titles remain distinguishable.
        var work = SystemParameters.WorkArea;
        var offset = (activeTransfers.Count % 6) * 28;
        popup.Left = Math.Max(work.Left, Math.Min(work.Right - popup.Width, Left + ActualWidth - popup.Width - 16 - offset));
        popup.Top = Math.Max(work.Top, Math.Min(work.Bottom - popup.Height, Top + 32 + offset));
        activeTransfers.Add(popup);
        popup.Show();
        var outcome = "";
        var succeeded = false;
        try
        {
            using var checkRequest = Request(HttpMethod.Get, "/api/admin/check");
            using var checkResponse = await http.SendAsync(checkRequest, popup.Cancellation);
            if (!checkResponse.IsSuccessStatusCode)
                throw new InvalidOperationException("Admin-Schlüssel fehlt oder ist ungültig (HTTP " + (int)checkResponse.StatusCode + ").");

            using var capabilityClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var capabilities = await ServerTransferResolver.DetectAsync(capabilityClient, uploadServer, popup.Cancellation);
            if (capabilities.DownloadMode == "smb")
            {
                await using var lease = capabilities.TransferLeases
                    ? await NasTransferLease.StartAsync(capabilityClient, uploadServer, clientId, capabilities.SmbShare!, popup.Cancellation)
                    : null;
                await EnsureNasConnectedWithPromptAsync(capabilities.SmbShare!, requireWrite: true, popup.Cancellation, popup.SetStatus, "Upload: " + job.Title);
                var target = ServerTransferResolver.ResolveSmbPackagePath(capabilities, job.RelativePath);
                try
                {
                    await job.CopyToNasAsync(target, (sent, total) => popup.Update(sent, total), popup.Cancellation);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new IOException(SmbAccessHelp.Explain(ex, capabilities.SmbShare, write: true), ex);
                }

                // Before registration an abort can safely remove this job's package.
                // Once the request has been sent, a lost response does not imply failure;
                // never delete a package which the server might already have registered.
                if (popup.Cancellation.IsCancellationRequested)
                {
                    await Task.Run(() => File.Delete(target));
                    popup.Cancellation.ThrowIfCancellationRequested();
                }
                popup.BeginUploadRegistration();
                using var register = Request(HttpMethod.Post, "/api/admin/games/register");
                register.Content = JsonContent.Create(job.Registration);
                HttpResponseMessage registrationResult;
                try { registrationResult = await http.SendAsync(register); }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
                {
                    throw new IOException("NAS-Datei übertragen, Registrierung unbestätigt. Bitte Katalog und NAS-Datei prüfen: " +
                        job.RelativePath, ex);
                }
                using var result = registrationResult;
                if (!result.IsSuccessStatusCode)
                {
                    var detail = await result.Content.ReadAsStringAsync();
                    // A client rejection (except an ID conflict) definitely did not register the package.
                    if ((int)result.StatusCode is 400 or 401 or 403 or 404 or 426)
                        await Task.Run(() => File.Delete(target));
                    throw new InvalidOperationException("NAS-Datei übertragen, Registrierung fehlgeschlagen (HTTP " +
                        (int)result.StatusCode + "): " + detail);
                }
                await SaveUploadMetadataAsync(job, job.Id, Request);
                outcome = (job.IsMod ? "Mod" : "Spiel") + " direkt auf NAS hochgeladen.";
            }
            else
            {
                // Preserve the existing Windows/HTTP server fallback.
                using var request = Request(HttpMethod.Post, "/api/admin/upload");
                using var multipart = new MultipartFormDataContent();
                using var file = File.OpenRead(job.FilePath);
                using var stream = new ProgressStreamContent(file,
                    (sent, total) => popup.Update(sent, total), popup.Cancellation);
                stream.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                multipart.Add(stream, "file", Path.GetFileName(job.FilePath));
                multipart.Add(new StringContent(job.Name), "name");
                multipart.Add(new StringContent(job.Version), "version");
                request.Content = multipart;
                using var uploadClient = new HttpClient { Timeout = TimeSpan.FromHours(2) };
                using var response = await uploadClient.SendAsync(request, popup.Cancellation);
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException("HTTP " + (int)response.StatusCode + ": " + await response.Content.ReadAsStringAsync());
                popup.BeginUploadRegistration();
                var uploaded = await response.Content.ReadFromJsonAsync<GameInfo>();
                if (uploaded is null) throw new InvalidOperationException("Server hat keine Spiel-ID zurückgegeben.");
                await SaveUploadMetadataAsync(job, uploaded.Id, Request);
                outcome = job.IsMod ? "Mod hochgeladen und Hauptspiel zugeordnet." : "Spiel hochgeladen.";
            }
            succeeded = true;
            await RefreshAsync();
            // If another refresh was already running, the next timer tick must fetch the new catalog.
            nextLibraryRefresh = 0;
        }
        catch (OperationCanceledException) when (popup.Cancellation.IsCancellationRequested)
        {
            outcome = "Upload abgebrochen.";
            ClientLog.Write(LogSeverity.WARN, "Upload", job.Title + ": " + outcome);
        }
        catch (Exception ex)
        {
            outcome = "Upload fehlgeschlagen: " + ex.Message;
            ClientLog.Write(LogSeverity.ERROR, "Upload", job.Title + ": " + outcome, ex);
        }
        finally
        {
            activeTransfers.Remove(popup);
            StatusText.Text = job.Title + ": " + outcome;
            // Keep the result visible for this specific job; it can be dismissed independently.
            popup.ShowUploadResult(outcome, succeeded);
        }
    }

    private async Task SaveUploadMetadataAsync(UploadJob job, string gameId,
        Func<HttpMethod, string, HttpRequestMessage> requestFactory)
    {
        var path = "/api/admin/games/" + Uri.EscapeDataString(gameId);
        if (job.Mod is { } mod)
        {
            using var modRequest = requestFactory(HttpMethod.Put, path + "/mod");
            modRequest.Content = JsonContent.Create(mod);
            using var modResponse = await http.SendAsync(modRequest);
            if (!modResponse.IsSuccessStatusCode)
                throw new InvalidOperationException("Paket registriert, aber Mod-Zuordnung fehlgeschlagen: " +
                    await modResponse.Content.ReadAsStringAsync());
        }
        using var tagsRequest = requestFactory(HttpMethod.Put, path + "/tags");
        tagsRequest.Content = JsonContent.Create(job.Tags);
        using var tagsResponse = await http.SendAsync(tagsRequest);
        if (!tagsResponse.IsSuccessStatusCode)
            throw new InvalidOperationException("Paket registriert, aber Tags konnten nicht gespeichert werden (HTTP " +
                (int)tagsResponse.StatusCode + ").");
    }

    private async void DeleteGame_Click(object sender, RoutedEventArgs e)
    {
        if (server is null || GamesList.SelectedItem is not GameInfo game)
        {
            StatusText.Text = "Bitte zuerst verbinden und ein Spiel auswählen.";
            return;
        }
        var confirmation = MessageBox.Show(
            "Soll das Spiel \"" + game.Name + "\" (Version " + game.Version + ") wirklich vom Server gelöscht werden?\n\n" +
            "Der Eintrag in der Bibliothek und das gespeicherte ZIP-/EXE-Paket werden dauerhaft entfernt.\n" +
            "Bereits heruntergeladene Dateien auf anderen PCs bleiben erhalten.",
            "Spiel endgültig löschen?", MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirmation != MessageBoxResult.Yes) return;
        try
        {
            using var request = AdminRequest(HttpMethod.Delete, "/api/admin/games/" + Uri.EscapeDataString(game.Id));
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                await RefreshAsync();
                StatusText.Text = "Spiel \"" + game.Name + "\" wurde vom Server gelöscht.";
            }
            else if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                StatusText.Text = "Löschen verweigert: Admin-Schlüssel fehlt oder ist ungültig.";
            else if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                await RefreshAsync();
                StatusText.Text = "Spiel wurde auf dem Server nicht mehr gefunden.";
            }
            else
                StatusText.Text = "Löschen fehlgeschlagen (HTTP " + (int)response.StatusCode + "): " + await response.Content.ReadAsStringAsync();
        }
        catch (Exception ex) { StatusText.Text = "Löschen fehlgeschlagen: " + ex.Message; }
    }


    private string? requestedLocalPackage;

    private void InstallLocalPackage(GameInfo game)
    {
        if (!TryGetDownloadedPackage(game, out var package))
        {
            MessageBox.Show(this, "Kein vollständig heruntergeladenes Paket gefunden.", "Installieren");
            return;
        }
        requestedLocalPackage = package;
        Install_Click(GamesList, new RoutedEventArgs());
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        var localPackage = requestedLocalPackage;
        requestedLocalPackage = null;
        if (server is null || GamesList.SelectedItem is not GameInfo game)
        {
            StatusText.Text = "Bitte ein Spiel auswählen.";
            return;
        }

        // Use the configured installation directory without asking every time.
        var installRoot = settings.InstallDirectory;
        var targetFolder = Path.Combine(installRoot,
            string.Concat(game.Name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch)));
        using var logOperation = ClientLog.BeginOperation("DownloadInstall");
        using var logSecret = LogPrivacy.Protect(activeAdminKey);
        var popup = new TransferProgressWindow("Herunterladen und installieren: " + game.Name) { Owner = this };
        activeTransfers.Add(popup);
        popup.Show();
        var tempPackage = Path.Combine(settings.DownloadDirectory, "LANLauncher-" + Guid.NewGuid().ToString("N") + ".part");
        try
        {
            Directory.CreateDirectory(settings.DownloadDirectory);
            popup.SetStatus("HTTP: Mod-Konfiguration vom Launcher-Server abfragen …");
            var modConfig = serverConnected ? await GetModAsync(game, popup.Cancellation, popup.SetStatus)
                : settings.DownloadedMods.GetValueOrDefault(game.Id);
            if (modConfig is not null && FindBaseGameFolder(modConfig) is null)
            {
                MessageBox.Show(this, "Bitte zuerst das Hauptspiel installieren.",
                    "Mod benötigt Hauptspiel", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            string fileName;
            string extension;
            if (localPackage is not null)
            {
                if (!File.Exists(localPackage) || Path.GetExtension(localPackage).ToLowerInvariant() is not (".zip" or ".exe"))
                    throw new FileNotFoundException("Das heruntergeladene ZIP-/EXE-Paket ist nicht mehr vorhanden.", localPackage);
                fileName = Path.GetFileName(localPackage);
                extension = Path.GetExtension(fileName).ToLowerInvariant();
                await Task.Run(() => File.Copy(localPackage, tempPackage, overwrite: false), popup.Cancellation);
            }
            else
            {
                using var downloadClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
                fileName = await GamePackageTransfer.DownloadAsync(
                    downloadClient, server!, game.Id, tempPackage,
                    (received, total) => popup.Update(received, total, showDownloadSpeed: true),
                    popup.Cancellation, clientId,
                    share => EnsureNasConnectedWithPromptAsync(share, requireWrite: false, popup.Cancellation, popup.SetStatus, "Installation/Download"), popup.SetStatus, popup.SetOpeningWait);
                extension = Path.GetExtension(fileName).ToLowerInvariant();
                if (extension is not (".zip" or ".exe"))
                    throw new InvalidDataException("Der Server hat keinen gültigen ZIP-/EXE-Dateityp übermittelt.");

    
            }
            popup.Cancellation.ThrowIfCancellationRequested();
            ClientLog.Write(LogSeverity.INFO, "Installation", "Paketübertragung abgeschlossen; Installation wird vorbereitet.");
            popup.Finishing();
            activeTransfers.Remove(popup);
            popup.CloseAfterTransfer();

            if (modConfig is not null)
            {
                if (extension != ".zip")
                    throw new InvalidDataException("Mehrstufige Mods müssen als ZIP mit allen Installern hochgeladen werden.");
                await InstallModArchiveAsync(game, modConfig, tempPackage);
            }
            else if (extension == ".zip")
            {
                // Extract beside the final folder, not into it or onto the potentially different TEMP drive.
                var extractionFolder = ZipInstallDirectory.CreateStagingDirectory(installRoot, targetFolder);
                ClientLog.Write(LogSeverity.INFO, "Installation", "Temporärer ZIP-Ordner auf dem Ziellaufwerk vorbereitet.");
                try
                {
                    var preparationWindow = new InstallationWaitWindow { Owner = this };
                    preparationWindow.Show();
                    try
                    {
                        await Task.Run(() =>
                        {
                            using var archive = System.IO.Compression.ZipFile.OpenRead(tempPackage);
                        const long maxUncompressedBytes = 40L * 1024 * 1024 * 1024;
                        long totalSize = 0;
                        foreach (var entry in archive.Entries)
                        {
                            checked { totalSize += entry.Length; }
                            if (totalSize > maxUncompressedBytes)
                                throw new InvalidDataException("Archiv überschreitet die maximale entpackte Größe (40 GB).");
                        }
                            archive.ExtractToDirectory(extractionFolder, overwriteFiles: false);
                        });
                    }
                    finally
                    {
                        preparationWindow.Close();
                    }
                    StatusText.Text = "Installationspaket temporär entpackt.";
                    // Installer archives contain setup programs rather than an already playable game.
                    // Let the user explicitly approve each executable, in a predictable order.
                    var installers = Directory.GetFiles(extractionFolder, "*.exe", SearchOption.AllDirectories)
                        .Where(path =>
                        {
                            var name = Path.GetFileName(path);
                            return name.StartsWith("setup", StringComparison.OrdinalIgnoreCase) ||
                                   name.StartsWith("install", StringComparison.OrdinalIgnoreCase) ||
                                   name.Contains("patch", StringComparison.OrdinalIgnoreCase) ||
                                   name.Contains("fix", StringComparison.OrdinalIgnoreCase);
                        })
                        .OrderBy(path =>
                        {
                            var name = Path.GetFileName(path);
                            return name.StartsWith("setup", StringComparison.OrdinalIgnoreCase) ||
                                   name.StartsWith("install", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                        })
                        .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    if (installers.Length > 0)
                    {
                        var orderWindow = new InstallerOrderWindow(extractionFolder, installers) { Owner = this };
                        if (orderWindow.ShowDialog() != true)
                        {
                            StatusText.Text = "Installation abgebrochen. Temporäre Dateien werden entfernt.";
                            return;
                        }
                        installers = orderWindow.OrderedInstallers;
                        using var keyWindow = InstallationKeyWindow.Find(extractionFolder, settings.DarkMode);
                        if (keyWindow != null)
                        {
                            if (serverConnected && server != null)
                            {
                                var endpoint = server + "/api/games/" + Uri.EscapeDataString(game.Id) + "/key-usage";
                                keyWindow.SyncUsage = async fingerprint =>
                                {
                                    using var request = PresenceReporter.JsonPost(endpoint, new KeyUsageRequest(clientId, fingerprint));
                                    using var reply = await http.SendAsync(request);
                                    reply.EnsureSuccessStatusCode();
                                    return await reply.Content.ReadFromJsonAsync<KeyUsageResponse>()
                                        ?? throw new InvalidDataException();
                                };
                            }
                            keyWindow.Owner = this;
                            keyWindow.Show();
                        }
                        for (var step = 0; step < installers.Length; step++)
                        {
                            var path = installers[step];
                            var proceed = MessageBox.Show(this,
                                "Schritt " + (step + 1) + " von " + installers.Length +
                                "\n\n" + Path.GetRelativePath(extractionFolder, path) +
                                "\n\nDieses Installationsprogramm jetzt starten?",
                                "Installation: " + game.Name, MessageBoxButton.YesNo,
                                MessageBoxImage.Question, MessageBoxResult.No);
                            if (proceed != MessageBoxResult.Yes)
                            {
                                StatusText.Text = "Installation unterbrochen. Temporäre Dateien werden entfernt.";
                                return;
                            }
                            using var process = System.Diagnostics.Process.Start(
                                new System.Diagnostics.ProcessStartInfo(path)
                                {
                                    UseShellExecute = true,
                                    WorkingDirectory = Path.GetDirectoryName(path)!
                                }) ?? throw new IOException("Installer konnte nicht gestartet werden: " + path);
                            await process.WaitForExitAsync();
                            if (process.ExitCode != 0)
                            {
                                var continueAfterError = MessageBox.Show(this,
                                    "Der Installer meldete Exitcode " + process.ExitCode +
                                    ".\n\nTrotzdem mit dem nächsten Schritt fortfahren?",
                                    "Installer abgeschlossen", MessageBoxButton.YesNo,
                                    MessageBoxImage.Warning, MessageBoxResult.No);
                                if (continueAfterError != MessageBoxResult.Yes) return;
                            }
                        }
                        keyWindow?.Dispose();
                        var installedExe = new OpenFileDialog
                        {
                            Title = "Spiel-EXE nach der Installation auswählen",
                            Filter = "Anwendungen (*.exe)|*.exe",
                            CheckFileExists = true,
                            InitialDirectory = Directory.Exists(targetFolder) ? targetFolder :
                                settings.InstallDirectory
                        };
                        if (installedExe.ShowDialog(this) == true)
                        {
                            settings.InstalledExecutables[game.Id] = installedExe.FileName;
                            settings.Save();
                            ClientLog.Write(LogSeverity.INFO, "Installation", "Mehrstufige Installation abgeschlossen.");
                            StatusText.Text = "Mehrstufige Installation abgeschlossen: " + game.Name;
                        }
                        else
                            StatusText.Text = "Installation abgeschlossen. Spiel-EXE bitte in den Einstellungen hinterlegen.";
                        return;
                    }
                    // Archives without installers represent portable games. Publish by same-parent
                    // rename after rechecking the target; never overwrite existing installed files.
                    await Task.Run(() => ZipInstallDirectory.Publish(extractionFolder, targetFolder));
                    ClientLog.Write(LogSeverity.INFO, "Installation", "Portables Spiel entpackt; Ziel=" + targetFolder);
                    var executable = GameExecutableFinder.FindBest(targetFolder, game.Name);
                    if (executable is null)
                    {
                        MessageBox.Show(this,
                            "Keine eindeutige Spiel-EXE erkannt. Bitte wähle die richtige Datei aus.",
                            "Spiel-EXE auswählen", MessageBoxButton.OK, MessageBoxImage.Information);
                        var executableDialog = new OpenFileDialog
                        {
                            Title = "Spiel-EXE auswählen",
                            Filter = "Anwendungen (*.exe)|*.exe",
                            InitialDirectory = targetFolder,
                            CheckFileExists = true
                        };
                        if (executableDialog.ShowDialog(this) == true)
                            executable = executableDialog.FileName;
                    }

                    if (executable is not null)
                    {
                        settings.InstalledExecutables[game.Id] = executable;
                        settings.Save();
                        var start = MessageBox.Show(this,
                            "Das Spiel wurde entpackt nach:\n" + targetFolder +
                            "\n\nMöchtest du diese EXE jetzt ausführen?\n" +
                            executable +
                            "\n\nStarte nur Programme aus vertrauenswürdigen ZIP-Dateien.",
                            "EXE nach Installation starten", MessageBoxButton.YesNo,
                            MessageBoxImage.Warning, MessageBoxResult.No);
                        if (start == MessageBoxResult.Yes)
                        {
                            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(executable)
                            {
                                UseShellExecute = true,
                                WorkingDirectory = Path.GetDirectoryName(executable)!
                            });
                            StatusText.Text = "EXE gestartet: " + executable;
                        }
                    }
                    else
                    {
                        MessageBox.Show(this,
                            "Das Spiel wurde entpackt nach:\n" + targetFolder +
                            "\n\nEs wurde keine eindeutige Spiel-EXE zum Starten ausgewählt.",
                            "Installation abgeschlossen", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                }
                catch
                {
                    throw;
                }
                finally
                {
                    if (Directory.Exists(extractionFolder))
                    {
                        try { Directory.Delete(extractionFolder, recursive: true); }
                        catch (Exception ex) { ClientLog.Write(LogSeverity.WARN, "Installation", "Temporäre Installationsdateien konnten nicht vollständig entfernt werden.", ex); StatusText.Text = "Temporäre Installationsdateien konnten nicht vollständig entfernt werden: " + ex.Message; }
                    }
                }
            }
            else
            {
                var detectedType = InstallerDetector.Detect(tempPackage, game.Name);
                var savedType = detectedType != "manual"
                    ? detectedType
                    : settings.InstallerTypes.GetValueOrDefault(game.Id) ?? "manual";
                var options = new InstallerOptionsWindow(game.Name, targetFolder, savedType, detectedType != "manual") { Owner = this };
                if (options.ShowDialog() == true)
                {
                    // Save the installer outside the actual game destination; the installer
                    // itself controls where game files are installed.
                    var installerFileName = Path.GetFileName(fileName);
                    if (string.IsNullOrWhiteSpace(installerFileName))
                        installerFileName = "setup.exe";
                    var installerPath = Path.Combine(settings.DownloadDirectory,
                        "LANLauncher-" + Guid.NewGuid().ToString("N") + "-" + installerFileName);
                    File.Move(tempPackage, installerPath);
                    var info = new System.Diagnostics.ProcessStartInfo(installerPath)
                    {
                        UseShellExecute = true,
                        WorkingDirectory = settings.DownloadDirectory
                    };
                    if (options.InstallerType == "nsis")
                    {
                        // NSIS requires /D= as the final argument, without quotes.
                        info.Arguments = "/D=" + targetFolder;
                    }
                    else if (options.InstallerType == "inno")
                    {
                        info.ArgumentList.Add("/DIR=" + targetFolder);
                    }
                    System.Diagnostics.Process.Start(info);
                    settings.InstallerTypes[game.Id] = options.InstallerType;
                    settings.Save();
                    ClientLog.Write(LogSeverity.INFO, "Installation", "Installationsassistent gestartet; Ziel=" + targetFolder);
                    StatusText.Text = "Installationsassistent gestartet. Zielordner im Assistenten prüfen: " + targetFolder;
                }
                else
                    StatusText.Text = "EXE-Installation nicht gestartet.";
            }
        }
        catch (OperationCanceledException) { ClientLog.Write(LogSeverity.WARN, "Installation", "Installation/Download abgebrochen."); StatusText.Text = "Installation/Download abgebrochen."; }
        catch (Exception ex) { ClientLog.Write(LogSeverity.ERROR, "Installation", "Installation fehlgeschlagen.", ex); StatusText.Text = "Installation fehlgeschlagen: " + ex.Message; }
        finally
        {
            if (File.Exists(tempPackage))
                try { File.Delete(tempPackage); } catch (IOException) { }
            if (activeTransfers.Remove(popup)) popup.CloseAfterTransfer();
        }
    }

    private async void DownloadPackage(ModConfiguration? downloadedMod)
    {
        if (server is null || GamesList.SelectedItem is not GameInfo game) { StatusText.Text = "Bitte ein Spiel auswählen."; return; }
        using var logOperation = ClientLog.BeginOperation("Download");
        using var logSecret = LogPrivacy.Protect(activeAdminKey);
        var popup = new TransferProgressWindow("Download: " + game.Name) { Owner = this };
        activeTransfers.Add(popup);
        popup.Show();
        string? outputPath = null;
        string? temporaryPath = null;
        bool completed = false;
        try
        {
            using var downloadClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            var package = await GamePackageTransfer.PrepareAsync(
                downloadClient, server, game.Id, popup.Cancellation, popup.SetStatus, resolveHttpName: true);
            var suggested = package.Name;
            Directory.CreateDirectory(settings.DownloadDirectory);
            var dialog = new SaveFileDialog { FileName = suggested, InitialDirectory = settings.DownloadDirectory, Filter = "Alle Dateien|*.*" };
            if (dialog.ShowDialog() != true) { StatusText.Text = "Download abgebrochen."; return; }
            outputPath = dialog.FileName;
            // Own a unique temporary file; cleanup must never delete a pre-existing .part.
            temporaryPath = outputPath + ".part-" + Guid.NewGuid().ToString("N");
            await GamePackageTransfer.DownloadPreparedAsync(
                downloadClient, package, temporaryPath,
                (received, total) => popup.Update(received, total, showDownloadSpeed: true),
                popup.Cancellation, clientId,
                    share => EnsureNasConnectedWithPromptAsync(share, requireWrite: false, popup.Cancellation, popup.SetStatus, "Paket-Download"), popup.SetStatus, popup.SetOpeningWait);
            popup.Cancellation.ThrowIfCancellationRequested();
            File.Move(temporaryPath, outputPath, true);
            completed = true;
            settings.DownloadedPackages[game.Id] = outputPath;
            if (downloadedMod == null) settings.DownloadedMods.Remove(game.Id);
            else settings.DownloadedMods[game.Id] = downloadedMod;
            settings.Save();
            ClientLog.Write(LogSeverity.INFO, "Download", "Paket vollständig gespeichert: " + outputPath);
            StatusText.Text = "Paket gespeichert: " + outputPath;
        }
        catch (OperationCanceledException) { ClientLog.Write(LogSeverity.WARN, "Download", "Download abgebrochen."); StatusText.Text = "Download abgebrochen."; }
        catch (Exception ex) { ClientLog.Write(LogSeverity.ERROR, "Download", "Download fehlgeschlagen.", ex); StatusText.Text = "Download fehlgeschlagen: " + ex.Message; }
        finally
        {
            if (!completed && temporaryPath is not null && File.Exists(temporaryPath))
                try { File.Delete(temporaryPath); } catch (IOException) { }
            activeTransfers.Remove(popup);
            popup.CloseAfterTransfer();
        }
    }

}
