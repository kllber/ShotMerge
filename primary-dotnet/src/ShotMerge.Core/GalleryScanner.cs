namespace ShotMerge.Core;

/// <summary>扫描归档根目录，返回按游戏分组的结果（供相册展示）。</summary>
public static class GalleryScanner
{
    private static readonly string[] ImageExtensions =
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".avif",
    };

    // .avif 通过 Magick.NET 按需解码并缓存（Avalonia 11 / SkiaSharp 2 本身不支持 AVIF）；
    // .jxr/.jxl/.exr/.hdr 仍然只识别、不预览。
    private static readonly string[] UnsupportedHdrExtensions =
    {
        ".jxr", ".jxl", ".exr", ".hdr",
    };

    public static bool IsSupportedImage(string path) =>
        ImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static bool IsUnsupportedHdrImage(string path) =>
        UnsupportedHdrExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<GameGroup> Scan(string root)
    {
        if (!Directory.Exists(root)) return Array.Empty<GameGroup>();

        var folders = new Dictionary<long, string>();
        var names = new Dictionary<long, string>();
        var filesByApp = new Dictionary<long, List<string>>();

        // 以文件名里的 AppID 为准分组；文件夹名只用来提供游戏名。
        // 这样即使文件夹内容被放混，相册也不会把两个游戏混在一起。
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var folderName = Path.GetFileName(dir);
            if (!Naming.TryParseAppId(folderName, out var folderAppId)) continue;

            folders[folderAppId] = dir;
            names[folderAppId] = ExtractGameName(folderName, folderAppId);

            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
            {
                if (!IsSupportedImage(file))
                    continue;

                var appId = folderAppId;
                if (ScreenshotName.TryParse(Path.GetFileName(file), out var fileAppId))
                    appId = fileAppId;

                if (!filesByApp.TryGetValue(appId, out var list))
                {
                    list = new List<string>();
                    filesByApp[appId] = list;
                }
                list.Add(file);
            }
        }

        var groups = new List<GameGroup>();

        foreach (var (appId, files) in filesByApp)
        {
            var ordered = files
                .Select(f => (
                    Path: f,
                    Time: ScreenshotName.TryParse(Path.GetFileName(f), out _, out var ts)
                        ? ts
                        : DateTime.MaxValue))
                .OrderBy(x => x.Time)
                .ThenBy(x => Path.GetFileName(x.Path), StringComparer.Ordinal)
                .Select(x => x.Path)
                .ToList();

            if (ordered.Count == 0) continue;

            var folder = folders.TryGetValue(appId, out var knownFolder)
                ? knownFolder
                : Path.GetDirectoryName(ordered[0]) ?? root;

            var name = names.TryGetValue(appId, out var knownName)
                ? knownName
                : ExtractGameName(Path.GetFileName(folder), appId);

            groups.Add(new GameGroup(appId, name, folder, ordered));
        }

        return groups.OrderByDescending(g => g.Latest).ToList();
    }

    public static string ExtractGameName(string folderName, long appId)
    {
        var suffix = "_" + appId;
        return folderName.EndsWith(suffix, StringComparison.Ordinal)
            ? folderName[..^suffix.Length]
            : folderName;
    }
}
