using System.Diagnostics;
using System.Net.Http;
using LanLauncher.Client.Logging;
using LanLauncher.Shared;

namespace LanLauncher.Client;

public partial class MainWindow
{
    private readonly SemaphoreSlim presenceGate = new(1, 1);
    private readonly HttpClient presenceHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(5) };
    private PresenceSession? presenceSession;
    private Process? runningGameProcess;
    private string? runningGameId;

    private async Task UpdatePresenceAsync()
    {
        var session = presenceSession;
        if (session is null || !serverConnected) return;
        await presenceGate.WaitAsync();
        try
        {
            if (!ReferenceEquals(session, presenceSession) || !serverConnected) return;
            if (runningGameProcess is not null)
            {
                try
                {
                    if (runningGameProcess.HasExited)
                    {
                        runningGameProcess.Dispose();
                        runningGameProcess = null;
                        runningGameId = null;
                    }
                }
                catch (InvalidOperationException)
                {
                    runningGameProcess = null;
                    runningGameId = null;
                }
            }
            var playing = runningGameProcess is not null && runningGameId is not null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var secret = LogPrivacy.Protect(session.AdminKey);
            var rejoined = await PresenceReporter.ReportAsync(presenceHttp, session,
                playing ? "Im Spiel" : "Online", playing ? runningGameId : null, timeout.Token);
            if (rejoined && ReferenceEquals(session, presenceSession))
                ClientLog.Write(LogSeverity.INFO, "Server", "Player-Status nach automatischer Wiederanmeldung wiederhergestellt.");
        }
        finally { presenceGate.Release(); }
    }

    private void TrackGameProcess(Process? process, string gameId)
    {
        if (process is null) return;
        runningGameProcess?.Dispose();
        runningGameProcess = process;
        runningGameId = gameId;
        try
        {
            process.Exited += (_, _) => Dispatcher.InvokeAsync(() =>
            {
                if (runningGameProcess == process) _ = UpdatePresenceAsyncSafely();
            });
            process.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Periodic HasExited checks still work without event notifications.
        }
        _ = UpdatePresenceAsyncSafely();
    }

    private async Task UpdatePresenceAsyncSafely()
    {
        try { await UpdatePresenceAsync(); }
        catch (Exception ex) { ClientLog.Write(LogSeverity.WARN, "Server", "Spielstatus konnte nicht gesendet werden; erneuter Abruf folgt.", ex); }
    }
}
