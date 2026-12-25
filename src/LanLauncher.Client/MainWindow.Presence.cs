using System.Diagnostics;
using System.Net.Http.Json;
using LanLauncher.Shared;

namespace LanLauncher.Client;

public partial class MainWindow
{
    private readonly SemaphoreSlim presenceGate = new(1, 1);
    private Process? runningGameProcess;
    private string? runningGameId;

    private async Task UpdatePresenceAsync()
    {
        if (server is null) return;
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
        var endpoint = server + "/api/status";
        var status = new StatusRequest(clientId, playing ? "Im Spiel" : "Online", playing ? runningGameId : null);
        await presenceGate.WaitAsync();
        try
        {
            using var response = await http.PostAsJsonAsync(endpoint, status);
            response.EnsureSuccessStatusCode();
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
        catch (Exception) { /* Next periodic refresh retries presence. */ }
    }
}
