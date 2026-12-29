using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;

namespace LanLauncher.Client;

/// <summary>Report active direct transfers only to servers advertising this capability.</summary>
internal sealed class NasTransferLease(HttpClient client, string server, string clientId, string share)
    : IAsyncDisposable
{
    private readonly string token = Guid.NewGuid().ToString("N");
    private readonly CancellationTokenSource stop = new();
    private Task? renewal;

    internal static async Task<NasTransferLease> StartAsync(HttpClient client, string server,
        string? clientId, string share, CancellationToken cancellation)
    {
        if (string.IsNullOrEmpty(clientId))
            throw new InvalidOperationException("Bitte vor der NAS-Übertragung am Server anmelden.");
        var lease = new NasTransferLease(client, server, clientId, share);
        try
        {
            await lease.ReportAsync(true, cancellation).ConfigureAwait(false);
            lease.renewal = lease.RenewAsync();
            return lease;
        }
        catch
        {
            lease.stop.Dispose();
            throw;
        }
    }

    private async Task ReportAsync(bool active, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var result = await client.PostAsJsonAsync(server.TrimEnd('/') + "/api/transfers",
            new { clientId, token, active, smbShare = share }, deadline.Token).ConfigureAwait(false);
        if (result.StatusCode == HttpStatusCode.Conflict)
            throw new IOException("NAS-Ziel wird oder wurde geändert. Übertragung erneut starten.");
        result.EnsureSuccessStatusCode();
    }

    private async Task RenewAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(20), stop.Token).ConfigureAwait(false);
                await ReportAsync(true, stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            {
                // A temporary metadata outage must not interrupt an open SMB stream.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        if (renewal is not null) await renewal.ConfigureAwait(false);
        stop.Dispose();
        try { await ReportAsync(false, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            // The server also expires transfers after 90 seconds without a heartbeat.
        }
    }
}
