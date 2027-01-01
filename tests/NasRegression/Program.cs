using System.ComponentModel;
using System.Net;
using LanLauncher.Client;

var checks = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    Console.WriteLine("PASS: " + name);
    checks++;
}
var directory = Path.Combine(Path.GetTempPath(), "LanLauncher-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
var testLog = new LanLauncher.Client.Logging.ClientLogStore(new(Path.Combine(directory, "Logs")));
LanLauncher.Client.Logging.ClientLog.Configure(testLog);
try
{
    Check(!NasShareConnection.HasRequiredAccess(directory, false), "Share root alone is insufficient");
    Directory.CreateDirectory(Path.Combine(directory, "Games"));
    Check(NasShareConnection.HasRequiredAccess(directory, false), "Readable game directory is reused");
    Check(NasShareConnection.HasRequiredAccess(directory, true), "Writable game directory is reused");
    Check(!Directory.EnumerateFiles(Path.Combine(directory, "Games")).Any(), "Write probe is removed");
    Check(NasShareConnection.IsCredentialError(new Win32Exception(1326)), "Bad password is retryable");
    Check(NasShareConnection.IsCredentialError(new UnauthorizedAccessException()), "Access denied is retryable");
    Check(!NasShareConnection.IsCredentialError(new Win32Exception(1219)), "SMB conflict must not retry passwords");
    var caps = new TransferCapabilities(1, "smb", @"\\nas\share");
    const string nested = @"\\192.168.1.30\LAN Daten\Spiele Archiv\Sommer 2026";
    Check(NasShareConnection.ShareRoot(nested) == @"\\192.168.1.30\LAN Daten",
        "Authenticate at share root for a nested UNC");
    Check(ServerTransferResolver.ResolveSmbPackagePath(caps with { SmbShare = nested }, "Mods/game.zip")
        == nested + @"\Mods\game.zip", "Nested UNC with spaces retains the complete mod path");
    try { ServerTransferResolver.ResolveSmbPackagePath(caps, "../secret"); throw new Exception("Traversal accepted"); }
    catch (ArgumentException) { Check(true, "Traversal rejected"); }

    await ServerNasLoginRegression.RunAsync(Check);
    await PresenceRegression.RunAsync(Check);
    await UploadRegression.RunAsync(Check);
    ZipInstallationRegression.Run(Check);
    await CertificateRegression.RunAsync(Check);

    using var http = new HttpClient(new Handler(false));
    var target = Path.Combine(directory, "package.zip");
    var progress = 0L;
    var name = await GamePackageTransfer.DownloadAsync(http, "http://test", "game", target,
        (received, _) => progress = received, default, ensureNasConnected: _ => throw new Exception("HTTP requested NAS login"));
    Check(name == "game.zip" && File.ReadAllText(target) == "package" && progress == 7,
        "Legacy HTTP download preserves payload and progress without NAS login");
    using var smb = new HttpClient(new Handler(true));
    var prompts = 0;
    Task Login(string share)
    {
        Check(share == @"\\nas\share", "Login receives correct share");
        prompts++;
        throw new OperationCanceledException();
    }
    var packageName = await GamePackageTransfer.GetPackageNameAsync(smb, "http://test", "game", default);
    Check(packageName == "game.zip" && prompts == 0, "Package name needs metadata only, no SMB probe or login");
    try { await GamePackageTransfer.DownloadAsync(smb, "http://test", "game", Path.Combine(directory, "unused"), (_, _) => { }, default, ensureNasConnected: Login); }
    catch (OperationCanceledException) { }
    Check(prompts == 1 && !File.Exists(Path.Combine(directory, "unused")), "Download awaits login and honors cancellation before destination creation");
    var tracking = new TrackingHandler();
    using var tracked = new HttpClient(tracking);
    try
    {
        await GamePackageTransfer.DownloadAsync(tracked, "http://test", "game", target, (_, _) => { }, default,
            "player", _ => throw new OperationCanceledException());
    }
    catch (OperationCanceledException) { }
    Check(tracking.Events.SequenceEqual([true, false]) && tracking.Tokens.Distinct().Count() == 1,
        "Cancel after lease acquisition releases only this transfer");
    tracking.Reject = true;
    try
    {
        await GamePackageTransfer.DownloadAsync(tracked, "http://test", "game", target, (_, _) => { }, default,
            "player", _ => throw new Exception("Stale UNC reached SMB login"));
        throw new Exception("Stale UNC accepted");
    }
    catch (IOException) { Check(tracking.Events.SequenceEqual([true, false, true]), "Stale transfer rejected before SMB access"); }
    if (args.Contains("--nas-config-only"))
    {
        Console.WriteLine($"{checks} NAS configuration and protocol checks passed.");
        return;
    }
    await DownloadRegression.RunAsync(Check, directory);
    await PreparationRegression.RunAsync(Check, directory);
    await OpenRegression.RunAsync(Check, directory);
    await LoggingRegression.RunAsync(Check, directory);
    await OpeningWaitRegression.RunAsync(Check, directory);
    Console.WriteLine($"{checks} checks passed.");
}
finally { await testLog.DisposeAsync(); Directory.Delete(directory, true); }

sealed class Handler(bool smb) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri!.AbsolutePath == "/api/capabilities")
            return Task.FromResult(smb
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { protocolVersion = 1, downloadMode = "smb", smbShare = @"\\nas\share" })) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        if (smb) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent("{\"relativePath\":\"Games/game.zip\"}") });
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("package") });
    }
}

sealed class TrackingHandler : HttpMessageHandler
{
    public bool Reject;
    public List<bool> Events = [];
    public List<string> Tokens = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        const string share = @"\\nas\share\One Two\Games Archive";
        if (request.RequestUri!.AbsolutePath == "/api/capabilities")
            return new(HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(
                new TransferCapabilities(1, "smb", share, true)) };
        if (request.RequestUri.AbsolutePath == "/api/games/game/package-location")
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"relativePath\":\"Games/game.zip\"}") };
        if (request.RequestUri.AbsolutePath != "/api/transfers" || request.Method != HttpMethod.Post)
            throw new Exception("Unexpected API call");
        using var payload = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        var data = payload.RootElement;
        if (data.GetProperty("clientId").GetString() != "player" || data.GetProperty("smbShare").GetString() != share)
            throw new Exception("Wrong transfer data");
        Events.Add(data.GetProperty("active").GetBoolean());
        Tokens.Add(data.GetProperty("token").GetString()!);
        return new(Reject ? HttpStatusCode.Conflict : HttpStatusCode.OK);
    }
}
