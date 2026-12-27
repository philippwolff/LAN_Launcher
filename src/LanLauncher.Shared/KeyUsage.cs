namespace LanLauncher.Shared;

public sealed record KeyUsageRequest(string ClientId, string? Fingerprint = null);
public sealed record KeyUsageResponse(string[] Used, bool AlreadyUsed);
