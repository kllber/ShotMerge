namespace ShotMerge.Core;

public sealed record GameGroup(
    long AppId,
    string GameName,
    string FolderPath,
    IReadOnlyList<string> Files)
{
    public string? CoverPath => Files.Count > 0 ? Files[0] : null;

    public int Count => Files.Count;

    public DateTime Latest
    {
        get
        {
            var latest = DateTime.MinValue;
            foreach (var file in Files)
            {
                if (ScreenshotName.TryParse(Path.GetFileName(file), out _, out var ts) && ts > latest)
                    latest = ts;
            }
            return latest;
        }
    }
}
