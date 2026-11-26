namespace ShotMerge.Server;

public sealed class ManifestRequest
{
    public long AppId { get; set; }
    public string? AppName { get; set; }
    public string? DeviceName { get; set; }
    public List<ManifestFile> Files { get; set; } = new();
}

public sealed class ManifestFile
{
    public string FileId { get; set; } = "";
    public string Name { get; set; } = "";
    public long Size { get; set; }
}

public sealed record PendingFile(long AppId, string? AppName, string DeviceName, string Name, long Size, string RecordId, DateTime LastSeenUtc);
