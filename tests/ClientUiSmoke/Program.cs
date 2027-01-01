using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Markup;
using System.Xml.Linq;
using LanLauncher.Client;
using LanLauncher.Client.Logging;
using LanLauncher.Shared;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var output = Path.GetFullPath(args.Length > 0 ? args[0] : ".artifacts/diagnostics-ui");
        Directory.CreateDirectory(output);
        var log = new ClientLogStore(new(Path.Combine(output, "Logs-" + Guid.NewGuid().ToString("N"))));
        ClientLog.Configure(log);
        // Load the actual styles without running the launcher's Startup event or update checks.
        XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var resourceXml = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestAppResources.xaml"));
        var dictionary = new XElement(ns + "ResourceDictionary",
            new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"),
            resourceXml.Root!.Element(ns + "Application.Resources")!.Elements());
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown,
            Resources = (ResourceDictionary)XamlReader.Parse(dictionary.ToString()) };
        try
        {
            VerifyUninstallGuard();
            foreach (var severity in Enum.GetValues<LogSeverity>())
                log.Write(severity, "SMB", "Diagnosebeispiel: Dateiöffnung und ReadAsync; Windows-Kontext verfügbar.", operationId: "Download-123456");
            log.FlushAsync().GetAwaiter().GetResult();
            foreach (var dark in new[] { false, true })
            {
                log.FlushAsync().GetAwaiter().GetResult();
                var expected = log.ReadAsync().GetAwaiter().GetResult().Entries;
                var window = new SettingsWindow(new LauncherSettings { DarkMode = dark })
                {
                    Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual
                };
                window.Show();
                Pump();
                window.UpdateLayout();
                foreach (var name in new[] { "DarkModeCheckBox", "AdminModeCheckBox" })
                {
                    var box = (CheckBox)window.FindName(name);
                    var original = box.IsChecked;
                    if (name == "DarkModeCheckBox" && original != dark)
                        throw new Exception("Settings dark mode state incorrect");
                    foreach (var state in new[] { false, true })
                    {
                        box.IsChecked = state;
                        box.ApplyTemplate();
                        var square = box.Template.FindName("SettingsCheckBackground", box) as Border;
                        var mark = box.Template.FindName("SettingsCheckMark", box) as System.Windows.Shapes.Path;
                        if (square?.Background is not SolidColorBrush fill || fill.Color != Colors.White ||
                            mark?.Stroke is not SolidColorBrush ink || ink.Color != Colors.Black ||
                            mark.Visibility != (state ? Visibility.Visible : Visibility.Collapsed))
                            throw new Exception("Settings checkbox contrast or state incorrect: " + name);
                    }
                    box.IsChecked = original;
                }
                var root = (FrameworkElement)window.Content;
                var panel = Find<DiagnosticsPanel>(root) ?? throw new Exception("Diagnosis panel missing");
                var list = (ListBox)panel.FindName("EntriesList");
                if (list.Items.Count != expected.Count)
                {
                    log.FlushAsync().GetAwaiter().GetResult();
                    var errors = log.ReadAsync().GetAwaiter().GetResult().Entries.Where(e => e.Severity == LogSeverity.ERROR).Select(e => e.ExceptionDetails);
                    throw new Exception("Automatic live loading failed: " + list.Items.Count +
                        "; status=" + ((TextBlock)panel.FindName("StorageStatus")).Text + "; same source=" + ReferenceEquals(panel.Source, log) + "\n" + string.Join("\n", errors));
                }
                var filter = (CheckBox)panel.FindName("DebugFilter");
                filter.IsChecked = false;
                filter.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                if (list.Items.Count != expected.Count(e => e.Severity != LogSeverity.DEBUG)) throw new Exception("DEBUG filter failed");
                filter.IsChecked = true;
                filter.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                if (list.Items.Count != expected.Count) throw new Exception("DEBUG filter restoration failed");
                log.Write(LogSeverity.INFO, "Client", "Live-Aktualisierung bei geöffneten Einstellungen geprüft.", operationId: "Download-live");
                log.FlushAsync().GetAwaiter().GetResult();
                Pump(1100);
                if (list.Items.Count != expected.Count + 1) throw new Exception("Live timer did not append a new persisted entry");
                root.Measure(new Size(root.ActualWidth, root.ActualHeight));
                root.Arrange(new Rect(0, 0, root.ActualWidth, root.ActualHeight));
                root.UpdateLayout();
                Pump();
                if (!Enumerable.Range(0, list.Items.Count).Select(i => list.ItemContainerGenerator.ContainerFromIndex(i))
                    .OfType<ListBoxItem>().Any(item => Find<TextBlock>(item)?.Text is { Length: > 0 }))
                    throw new Exception("Log row template/binding did not render");
                if (list.ActualHeight < 100 || root.ActualHeight < 500) throw new Exception("Scrollable log area collapsed");
                if (list.Background is not SolidColorBrush brush || (dark ? brush.Color.R > 100 : brush.Color.R < 200))
                    throw new Exception("Log list theme contrast incorrect");
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth), (int)Math.Ceiling(root.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                var visual = new DrawingVisual();
                using (var drawing = visual.RenderOpen())
                {
                    drawing.DrawRectangle(window.Background, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
                    drawing.DrawRectangle(new VisualBrush(root), null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
                }
                bitmap.Render(visual);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var file = File.Create(Path.Combine(output, dark ? "settings-dark.png" : "settings-light.png"))) encoder.Save(file);
                Console.WriteLine("PASS: " + (dark ? "Dark" : "Light") + " settings: live entries, level filters, usable log area, theme contrast, screenshot.");
                window.Close();
                VerifyOpeningWindow(dark, output);
                VerifyParallelUploadWindows(dark);
                VerifyInstallerWindow(dark, output);
                VerifyModDialog(dark, output);
                VerifyLibrary(dark, output);
                VerifyKeyWindow(dark, output);
            }
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app.Shutdown(); log.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    private static void Pump(int milliseconds = 300)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void VerifyOpeningWindow(bool dark, string output)
    {
        var window = new TransferProgressWindow("Download: Testpaket")
        {
            Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        window.Show();
        Pump();
        ThemeManager.Apply(dark);
        using var release = new ManualResetEventSlim();
        using var preparation = NasPreparation.AcquireAsync(@"\\ui-open-" + Guid.NewGuid().ToString("N") + @"\Games",
            false, "WPF opening test", default).GetAwaiter().GetResult();
        var calls = 0;
        var opening = preparation.RunOpeningAsync(() =>
        {
            Interlocked.Increment(ref calls); release.Wait(); return new MemoryStream(new byte[] { 1, 2, 3 });
        }, stream => stream.Dispose(), window.Cancellation, window.SetOpeningWait, TimeSpan.FromMilliseconds(40));
        MemoryStream? result = null;
        try
        {
            var keepWaiting = (Button)window.FindName("ContinueWaitingButton");
            var cancel = (Button)window.FindName("CancelButton");
            var details = (TextBlock)window.FindName("TransferDetails");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (keepWaiting.Visibility != Visibility.Visible && clock.Elapsed < TimeSpan.FromSeconds(5)) Pump(25);
            if (keepWaiting.Visibility != Visibility.Visible || !cancel.IsEnabled || details.Text != SmbFileOpening.WaitingMessage)
                throw new Exception("Slow open waiting UI missing");
            SavePreview(window, Path.Combine(output, dark ? "opening-wait-dark.png" : "opening-wait-light.png"));
            keepWaiting.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Pump(600);
            if (calls != 1 || opening.IsCompleted || keepWaiting.Visibility != Visibility.Collapsed)
                throw new Exception("Continue waiting restarted/completed the opening instead of awaiting the same task");
            release.Set();
            clock.Restart();
            while (!opening.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(5)) Pump(25);
            if (!opening.IsCompleted) throw new Exception("Open did not complete after native release");
            result = opening.GetAwaiter().GetResult();
            Pump(50);
            if (keepWaiting.Visibility != Visibility.Collapsed) throw new Exception("Wait notice was not cleared on success");
            window.Update(1024 * 1024, 4 * 1024 * 1024, true);
            if (!details.Text.Contains($"Download: {0.0:0.00} MB/s") || !details.Text.Contains("Restzeit:"))
                throw new Exception("Preparation time polluted initial transfer speed/ETA");
            Pump(600);
            window.Update(2 * 1024 * 1024, 4 * 1024 * 1024, true);
            if (!details.Text.Contains("50,0") && !details.Text.Contains("50.0")) throw new Exception("Transfer percentage missing");
            if (TransferProgressWindow.FormatRemaining(1024, 2048, 1024) != "00:01" ||
                TransferProgressWindow.FormatRemaining(2048, 2048, 1024) != "00:00") throw new Exception("ETA calculation incorrect");
            SavePreview(window, Path.Combine(output, dark ? "opening-progress-dark.png" : "opening-progress-light.png"));
            window.SetOpeningWait(true); // A stale notification must not replace active progress.
            if (keepWaiting.Visibility != Visibility.Collapsed) throw new Exception("Stale wait notification replaced transfer progress");
            window.CancelTransfer();
            if (!window.Cancellation.IsCancellationRequested || cancel.IsEnabled) throw new Exception("Cancel button/token state incorrect");
            Console.WriteLine("PASS: " + (dark ? "Dark" : "Light") + " SMB waiting: same operation, continue/cancel controls, automatic transition, progress/speed/ETA, previews.");
        }
        finally
        {
            window.CancelTransfer();
            release.Set();
            result?.Dispose();
            window.CloseAfterTransfer();
        }
    }

    private static void VerifyParallelUploadWindows(bool dark)
    {
        var a = new TransferProgressWindow("Upload: Spiel A") { ShowActivated = false, Left = -20000, Top = -20000 };
        var b = new TransferProgressWindow("Upload: Mod B") { ShowActivated = false, Left = -20000, Top = -20000 };
        try
        {
            a.Show();
            b.Show();
            ThemeManager.Apply(dark);
            a.Update(50, 100);
            b.Update(75, 100);
            if (((ProgressBar)a.FindName("TransferBar")).Value != 50 ||
                ((ProgressBar)b.FindName("TransferBar")).Value != 75)
                throw new Exception("Upload progress windows share state");
            a.CancelTransfer();
            if (!a.Cancellation.IsCancellationRequested || b.Cancellation.IsCancellationRequested)
                throw new Exception("Cancel affected another upload");
            b.BeginUploadRegistration();
            b.CancelTransfer();
            if (b.Cancellation.IsCancellationRequested || ((Button)b.FindName("CancelButton")).IsEnabled)
                throw new Exception("Registration is incorrectly cancelable");
            a.ShowUploadResult("Abgebrochen", false);
            b.ShowUploadResult("Mod hochgeladen", true);
            if (((TextBlock)a.FindName("TransferDetails")).Text != "Abgebrochen" ||
                ((TextBlock)b.FindName("TransferDetails")).Text != "Mod hochgeladen" ||
                !((Button)b.FindName("CancelButton")).IsEnabled)
                throw new Exception("Missing separate upload result");
            Console.WriteLine("PASS: Parallel upload progress, independent cancellation and result windows");
        }
        finally { a.CloseAfterTransfer(); b.CloseAfterTransfer(); }
    }

    private static void VerifyKeyWindow(bool dark, string output)
    {
        var root = Directory.CreateTempSubdirectory("LanKeyTest-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "README.txt"), "readme");
            File.WriteAllText(Path.Combine(root, "keygen.exe"), "");
            if (InstallationKeyWindow.Find(root, dark) != null) throw new Exception("Unrelated file detected");
            var nested = Directory.CreateDirectory(Path.Combine(root, "Install")).FullName;
            File.WriteAllText(Path.Combine(nested, "CD-KEY.TXT"), "nested");
            using (var nestedWindow = InstallationKeyWindow.Find(root, dark))
                if (nestedWindow == null) throw new Exception("Nested key file missing");
            var file = Path.Combine(root, "cod4 keys.txt");
            File.WriteAllText(file, "TEST TEST DEMO ONLY 0000");
            using var window = InstallationKeyWindow.Find(root, dark) ?? throw new Exception("Key file missing");
            string? stored = null;
            window.SyncUsage = hash =>
            {
                if (hash != null) stored = hash;
                return Task.FromResult(new KeyUsageResponse(stored == null ? [] : [stored], false));
            };
            window.Left = window.Top = -20000;
            window.ShowInTaskbar = false;
            window.Show();
            Pump();
            var foreground = window.ForegroundOption;
            if (!window.Topmost || foreground.IsChecked != true) throw new Exception("Key window not topmost by default");
            foreground.IsChecked = false;
            if (window.Topmost) throw new Exception("Cannot disable topmost");
            foreground.IsChecked = true;
            if (!window.Topmost) throw new Exception("Cannot restore topmost");
            if (window.FileLabel.Text != "cod4 keys.txt" || window.Contents.Items.Count != 0 ||
                window.Contents.IsVisible) throw new Exception("Key should be hidden initially");
            void Toggle() => window.Reveal.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Toggle();
            Pump();
            var entry = (InstallationKeyWindow.Entry)window.Contents.Items[0];
            if (!window.Contents.IsVisible || !entry.CanMark || entry.Line != "TEST TEST DEMO ONLY 0000")
                throw new Exception("Read-only preview failed");
            CheckBox FirstCheckbox()
            {
                window.UpdateLayout();
                var row = (ListBoxItem)window.Contents.ItemContainerGenerator.ContainerFromIndex(0);
                return Find<CheckBox>(row) ?? throw new Exception("Key checkbox missing");
            }
            void SelectKey()
            {
                var box = FirstCheckbox();
                if (!box.IsEnabled) throw new Exception("Unused key checkbox disabled");
                box.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Pump();
                if (!window.MarkConfirmation.IsVisible || FirstCheckbox().IsChecked != true ||
                    window.Contents.Items[0] is not InstallationKeyWindow.Entry { Used: false, Pending: true } || stored != null)
                    throw new Exception("Click did not show an unsaved visible selection");
            }
            SelectKey();
            window.CancelMark.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Pump();
            if (window.MarkConfirmation.IsVisible || FirstCheckbox().IsChecked != false || stored != null)
                throw new Exception("Cancel changed server state or left a pending selection");

            // Reproduce a click while the five-second background poll is waiting.
            var delayed = new TaskCompletionSource<KeyUsageResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            var originalSync = window.SyncUsage!;
            window.SyncUsage = hash => hash is null ? delayed.Task : originalSync(hash);
            var reading = window.RefreshUsageAsync();
            SelectKey();
            window.ConfirmMark.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Pump();
            if (stored != null || window.ConfirmMark.IsEnabled)
                throw new Exception("Mark must wait for the active read and disable duplicate confirmation");
            delayed.SetResult(new KeyUsageResponse([], false));
            for (var attempt = 0; attempt < 30 && (stored is null || window.MarkConfirmation.IsVisible); attempt++)
                Pump(100);
            if (!reading.IsCompletedSuccessfully || stored?.Length != 64 || window.MarkConfirmation.IsVisible ||
                FirstCheckbox().IsChecked != true ||
                window.Contents.Items[0] is not InstallationKeyWindow.Entry { Used: true, CanMark: false, Pending: false })
                throw new Exception("Confirmed click was lost during concurrent refresh");
            window.SyncUsage = originalSync;
            Toggle();
            File.WriteAllText(file, "DEMO UNUSED\ntest-test-demo-only-0000");
            Toggle();
            Pump();
            if (window.Contents.Items[1] is not InstallationKeyWindow.Entry { Used: true })
                throw new Exception("Usage lost after reordering");
            // Check the actual template parts after the list generates enabled and disabled rows.
            ThemeManager.Apply(dark);
            window.UpdateLayout();
            Pump();
            for (var i = 0; i < window.Contents.Items.Count; i++)
            {
                var row = (ListBoxItem)window.Contents.ItemContainerGenerator.ContainerFromIndex(i);
                var checkBox = Find<CheckBox>(row) ?? throw new Exception("Key checkbox missing");
                checkBox.ApplyTemplate();
                var square = checkBox.Template.FindName("KeyCheckBackground", checkBox) as Border;
                var mark = checkBox.Template.FindName("KeyCheckMark", checkBox) as System.Windows.Shapes.Path;
                if (square?.Background is not SolidColorBrush fill || fill.Color != Colors.White ||
                    mark?.Stroke is not SolidColorBrush ink || ink.Color != Colors.Black ||
                    mark.Visibility != (i == 1 ? Visibility.Visible : Visibility.Collapsed) ||
                    checkBox.IsEnabled != (i == 0))
                    throw new Exception("Product key checkbox contrast or used/disabled state incorrect");
            }
            SavePreview(window, Path.Combine(output, dark ? "keys-dark.png" : "keys-light.png"));
            var savedFingerprint = stored;
            // A failed save must not pretend that the new key is globally used.
            window.SyncUsage = hash => hash is null ? originalSync(null) : throw new IOException();
            FirstCheckbox().RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Pump();
            window.ConfirmMark.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Pump();
            if (stored != savedFingerprint || FirstCheckbox().IsChecked != false ||
                window.MarkConfirmation.IsVisible ||
                window.Contents.Items[0] is not InstallationKeyWindow.Entry { Used: false, Pending: false, CanMark: false })
                throw new Exception("Failed mark falsely displayed as saved");
            window.SyncUsage = originalSync;
            window.RefreshUsageAsync().GetAwaiter().GetResult();
            if (window.Contents.Items[0] is not InstallationKeyWindow.Entry { Used: false, CanMark: true })
                throw new Exception("Key selection did not recover after a failed save");
            window.SyncUsage = _ => throw new IOException();
            window.RefreshUsageAsync().GetAwaiter().GetResult();
            if (window.Contents.Items[0] is not InstallationKeyWindow.Entry { CanMark: false })
                throw new Exception("Unconfirmed mark enabled");
            Toggle();
            if (window.Contents.Items.Count != 0 || window.Contents.IsVisible) throw new Exception("Hide failed");
            File.WriteAllText(file, new string('A', 65537));
            Toggle();
            if (!window.UsageStatus.Text.Contains("64 KB")) throw new Exception("Size limit missing");
            window.Close();
            if (window.Contents.Items.Count != 0) throw new Exception("Window retained text");
            Console.WriteLine($"PASS: {(dark ? "Dark" : "Light")} optional setup key file, privacy and size limit.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void VerifyUninstallGuard()
    {
        var settings = new LauncherSettings();
        const string exe = @"C:\LAN\Games\0AD\binaries\system\pyrogenesis.exe";
        foreach (var id in new[] { "current", "old", "0ad-0119b237" })
        {
            settings.KnownGames[id] = new(id, "0AD", "1.1");
            settings.InstalledExecutables[id] = exe;
        }
        var game = settings.KnownGames["current"];
        if (settings.SharesInstallationFolder(game, _ => false))
            throw new Exception("Duplicate 0AD registrations blocked the regular uninstaller");
        if (!settings.SharesInstallationFolder(game, id => id == "old"))
            throw new Exception("A mod sharing the base executable must remain protected");
        settings.InstalledExecutables["old"] = Path.ChangeExtension(exe, "other.exe");
        if (!settings.SharesInstallationFolder(game, _ => false))
            throw new Exception("Another executable in the same folder must remain protected");
        settings.InstalledExecutables["old"] = exe;
        settings.KnownGames["old"] = new("old", "Another Game", "1");
        if (!settings.SharesInstallationFolder(game, _ => false))
            throw new Exception("Different game sharing the same executable must remain protected");
        Console.WriteLine("PASS: 0AD duplicate registrations and shared folder guards.");
    }

    private static void VerifyLibrary(bool dark, string output)
    {
        GameInfo[] games = [new("sw", "Star Wars Interregnum Beta 2.51", "1"), new("c", "Company of Heroes", "1"),
            new("s", "Sins of a Solar Empire: Rebellion", "1"), new("b", "Blitzkrieg", "1"),
            new("4x", "Enhanced 4X", "1"), new("z", "Zoo", "1")];
        static string? Parent(string id) => id switch { "sw" or "4x" => "S", "b" => "c", _ => null };
        var entries = LibraryEntry.Group(games, Parent).ToArray();
        if (!entries.Select(e => e.Id).SequenceEqual(["c", "b", "s", "4x", "sw", "z"]) ||
            !entries.Where(e => e.Id is "sw" or "4x").Select(e => e.Id).SequenceEqual(["4x", "sw"]) ||
            !LibraryEntry.Group([games[0]], Parent).Single().IsMod ||
            LibraryEntry.Group(games, id => id == "c" ? "b" : Parent(id)).Count() != games.Length)
            throw new Exception("Library grouping, filter or missing parent incorrect");

        // Render the actual library markup without opening connections or the update checker.
        XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var markup = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestMainWindow.xaml"));
        var element = markup.Descendants(ns + "ListBox").Single(e => (string?)e.Attribute(x + "Name") == "GamesList");
        element.SetAttributeValue(XNamespace.Xmlns + "x", x.NamespaceName);
        element.Attribute("SelectionChanged")!.Remove();
        element.Attribute("MouseDoubleClick")!.Remove();
        var resources = Application.Current.Resources;
        resources["GameDisplayNameConverter"] = new GameDisplayNameConverter();
        resources["GameIconConverter"] = new GameIconConverter();
        resources["GameNotInstalledConverter"] = new GameNotInstalledConverter();
        var list = (ListBox)XamlReader.Parse(element.ToString());
        var window = new Window
        {
            Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false,
            Width = 440, Height = 260, Content = new Grid { Children = { list } }
        };
        GameNotInstalledConverter.ServerGameIds = new(StringComparer.OrdinalIgnoreCase) { "b" };
        list.ItemsSource = entries;
        window.Show();
        ThemeManager.Apply(dark);
        list.ItemsSource = LibraryEntry.Group(games.Reverse(), Parent).ToArray();
        list.SelectedIndex = 4;
        Pump();
        TextBlock Label(int i) => Find<TextBlock>((ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(i))!;
        if (Label(4).Text != "(Mod) Star Wars Interregnum Beta 2.51" || Label(2).Text != games[2].Name ||
            Math.Abs(Label(4).TranslatePoint(new Point(), list).X - Label(2).TranslatePoint(new Point(), list).X - 20) > .01 ||
            list.SelectedItem is not GameInfo { Id: "sw", Name: "Star Wars Interregnum Beta 2.51" } ||
            TextSearch.GetTextPath(list) != "Name" ||
            Label(3).Foreground is not SolidColorBrush fg || (dark ? fg.Color.R < 200 : fg.Color.R > 60))
            throw new Exception("Mod label, indentation, selection, search or contrast incorrect");
        SavePreview(window, Path.Combine(output, dark ? "library-dark.png" : "library-light.png"));
        GameNotInstalledConverter.ServerGameIds.Clear();
        window.Close();
        Console.WriteLine($"PASS: {(dark ? "Dark" : "Light")} library grouping, 20px indentation, search path, selection and refresh.");
    }

    private static void VerifyModDialog(bool dark, string output)
    {
        var config = new LanLauncher.Shared.ModConfiguration("sins", "", [], "Documents",
            @"My Games\Ironclad Games\Sins of a Solar Empire Rebellion\Mods-Rebellion v1.85",
            "Zip", "Base", ["EnabledMods.txt"]);
        var dialog = new ModSettingsWindow([new("sins", "Sins of a Solar Empire: Rebellion", "1.85")], config)
        {
            Left = -20000, Top = -20000, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual
        };
        dialog.Show();
        ThemeManager.Apply(dark);
        Pump();
        if (dialog.TargetBox.SelectedIndex != 1 || dialog.TargetPathBox.Text != config.TargetPath ||
            dialog.StepsBox.IsEnabled || dialog.LauncherBox.IsEnabled || dialog.FilesBox.Text != "EnabledMods.txt")
            throw new Exception("Mod configuration did not load");
        SavePreview(dialog, Path.Combine(output, dark ? "mod-dark.png" : "mod-light.png"));
        dialog.LaunchBox.SelectedIndex = 2;
        if (dialog.FilesBox.IsEnabled) throw new Exception("Manual mode allows automatic activation");
        dialog.InstallBox.SelectedIndex = dialog.LaunchBox.SelectedIndex = 0;
        if (!dialog.StepsBox.IsEnabled || !dialog.LauncherBox.IsEnabled) throw new Exception("Installer fields disabled");
        dialog.Close();
        Console.WriteLine($"PASS: {(dark ? "Dark" : "Light")} mod configuration and mode changes.");
    }

    private static void VerifyInstallerWindow(bool dark, string output)
    {
        var paths = Enumerable.Range(1, 40).Select(i => Path.Combine(output, "Setup", $"{i:D2} - Installation.exe")).ToArray();
        paths[3] = Path.Combine(output, "Extras", new string('W', 110) + ".exe");
        var window = new InstallerOrderWindow(output, paths)
        {
            Left = -20000, Top = -20000, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        window.Show();
        Pump();
        ThemeManager.Apply(dark);
        var list = (ListBox)window.FindName("InstallersList");
        list.SelectedIndex = 1;
        Pump();
        var normal = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
        var selected = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(1);
        if (list.Background is not SolidColorBrush bg || (dark ? bg.Color.R > 100 : bg.Color.R < 200) ||
            Find<TextBlock>(normal)?.Foreground is not SolidColorBrush fg || fg.Color != (dark ? Colors.White : Colors.Black) ||
            Find<TextBlock>(selected)?.Foreground is not SolidColorBrush ink || ink.Color != Colors.Black ||
            selected.Background is not SolidColorBrush highlight || highlight.Color.R < 160)
            throw new Exception("Installer selection or text contrast incorrect");
        var viewer = Find<ScrollViewer>(list)!;
        foreach (var axis in new[] { Orientation.Horizontal, Orientation.Vertical })
        {
            var bar = (ScrollBar)viewer.Template.FindName($"PART_{axis}ScrollBar", viewer);
            if (!bar.IsVisible || bar.Template.FindName("End", bar) is not RepeatButton arrow ||
                Find<TextBlock>(arrow)?.Text != (axis == Orientation.Horizontal ? "▶" : "▼"))
                throw new Exception($"Missing themed {axis} scrollbar");
        }
        SavePreview(window, Path.Combine(output, dark ? "installer-dark.png" : "installer-light.png"));
        if (!paths.SequenceEqual(window.OrderedInstallers)) throw new Exception("Installer order changed");
        window.Close();

        // The patch name deliberately does not match the automatic setup/install/patch/fix filter.
        var testRoot = Path.Combine(output, "installer-order-" + Guid.NewGuid().ToString("N"));
        var package = Path.Combine(testRoot, "Package");
        var extras = Path.Combine(package, "Extras");
        var outside = Path.Combine(testRoot, "Package-other");
        Directory.CreateDirectory(extras);
        Directory.CreateDirectory(outside);
        var setup = Path.Combine(package, "setup_earth_2150.exe");
        var patch = Path.Combine(extras, "ls_sp2121_mp2222.exe");
        var second = Path.Combine(extras, "second.EXE");
        var nonExe = Path.Combine(extras, "readme.txt");
        var externalExe = Path.Combine(outside, "other.exe");
        foreach (var file in new[] { setup, patch, second, nonExe, externalExe })
            File.WriteAllText(file, "test fixture, never executed");

        var manualWindow = new InstallerOrderWindow(package + Path.DirectorySeparatorChar, new[] { setup })
        {
            Left = -20000, Top = -20000, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        try
        {
            manualWindow.Show();
            Pump();
            ThemeManager.Apply(dark);
            var add = (Button)manualWindow.FindName("AddExeButton");
            var remove = (Button)manualWindow.FindName("RemoveButton");
            var up = (Button)manualWindow.FindName("UpButton");
            var down = (Button)manualWindow.FindName("DownButton");
            var manualList = (ListBox)manualWindow.FindName("InstallersList");
            if (!add.IsVisible || !add.IsEnabled || add.ActualWidth <= 0 || remove.IsEnabled)
                throw new Exception("Manual installer controls not usable");

            if (!manualWindow.TryAddInstaller(patch, out var reason))
                throw new Exception("Unrecognized patch could not be added: " + reason);
            if (!manualWindow.TryAddInstaller(second, out reason))
                throw new Exception("Second manual EXE could not be added: " + reason);
            foreach (var invalid in new[] { setup, patch, patch.ToUpperInvariant(), externalExe, nonExe,
                         Path.Combine(extras, "missing.exe") })
                if (manualWindow.TryAddInstaller(invalid, out _))
                    throw new Exception("Duplicate, non-package or non-EXE accepted: " + invalid);

            if (!new[] { setup, patch, second }.SequenceEqual(manualWindow.OrderedInstallers) ||
                manualList.SelectedIndex != 2 || !up.IsEnabled || down.IsEnabled || !remove.IsEnabled)
                throw new Exception("Manual EXEs were not appended and selected correctly");

            up.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (!new[] { setup, second, patch }.SequenceEqual(manualWindow.OrderedInstallers))
                throw new Exception("Manual EXE could not be moved up");
            down.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (!new[] { setup, patch, second }.SequenceEqual(manualWindow.OrderedInstallers))
                throw new Exception("Manual EXE could not be moved down");
            remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (!new[] { setup, patch }.SequenceEqual(manualWindow.OrderedInstallers) || !File.Exists(second))
                throw new Exception("Removing an installer must only remove its list entry");
            SavePreview(manualWindow, Path.Combine(output, dark ? "installer-manual-dark.png" : "installer-manual-light.png"));
            remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (!new[] { setup }.SequenceEqual(manualWindow.OrderedInstallers) || remove.IsEnabled)
                throw new Exception("Last installer must remain in the order");
        }
        finally
        {
            manualWindow.Close();
            Directory.Delete(testRoot, true);
        }
        Console.WriteLine($"PASS: {(dark ? "Dark" : "Light")} installer list, scrollbars, manual EXEs, validation, reordering and removal.");
    }

    private static void SavePreview(Window window, string path)
    {
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(root.ActualWidth, root.ActualHeight));
        root.Arrange(new Rect(0, 0, root.ActualWidth, root.ActualHeight));
        root.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth), (int)Math.Ceiling(root.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(window.Background, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            drawing.DrawRectangle(new VisualBrush(root), null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
        }
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private static T? Find<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T match) return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (Find<T>(VisualTreeHelper.GetChild(parent, i)) is { } found) return found;
        return null;
    }
}
