namespace ShotMerge.Core;

public sealed record ScreenshotFile(
    string FileId,          // sha256
    long AppId,
    string OriginalName,
    long Size);

public sealed record GameBatch(
    long AppId,
    string? AppName,
    IReadOnlyList<ScreenshotFile> Files);

public sealed record PeerInfo(
    string DeviceId,
    string DeviceName,
    string Address,
    int Port);

public sealed record PairResult(string Token, string ServerFingerprint);

public sealed record ManifestResult(
    IReadOnlyList<ScreenshotFile> Missing,
    IReadOnlyList<ScreenshotFile> Have);
