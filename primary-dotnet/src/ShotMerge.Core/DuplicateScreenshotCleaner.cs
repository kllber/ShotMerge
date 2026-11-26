namespace ShotMerge.Core;

public sealed record DuplicateCleanupItem(string Source, string Destination);

public sealed record DuplicateCleanupResult(
    int Moved,
    int Failed,
    string? DestinationRoot,
    IReadOnlyList<DuplicateCleanupItem> Items,
    string? Error = null);

/// <summary>
/// 同一游戏目录里，同一个截图基名如果同时存在多种扩展名（例如 jpg 和 png），
/// 保留最大的文件（未压缩副本），把较小的重复压缩图移到桌面目录。
/// 不删除文件；只移动，并且只在整理/新文件落盘后按文件夹扫描一次。
/// </summary>
public static class DuplicateScreenshotCleaner
{
    public const string DesktopFolderName = "ShotMerge_重复压缩截图";
    private static readonly TimeSpan StableTime = TimeSpan.FromSeconds(2);

    /// <summary>每次清理后触发；只有 Moved &gt; 0 时由调用方决定是否提示。</summary>
    public static event Action<DuplicateCleanupResult>? Cleaned;

    public static async Task<DuplicateCleanupResult> CleanFolderAsync(
        string gameFolder,
        CancellationToken ct = default)
    {
        var result = await CleanFolderCoreAsync(gameFolder, ct);
        if (result.Moved > 0) Notify(result);
        return result;
    }

    public static async Task<DuplicateCleanupResult> CleanAllAsync(
        string screenshotRoot,
        CancellationToken ct = default)
    {
        if (!Directory.Exists(screenshotRoot))
            return new DuplicateCleanupResult(0, 0, null, Array.Empty<DuplicateCleanupItem>());

        var moved = 0;
        var failed = 0;
        var items = new List<DuplicateCleanupItem>();
        string? destinationRoot = null;
        string? error = null;

        foreach (var dir in Directory.EnumerateDirectories(
                     screenshotRoot, "*", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            if (!Naming.TryParseAppId(Path.GetFileName(dir), out _)) continue;

            var result = await CleanFolderCoreAsync(dir, ct);
            moved += result.Moved;
            failed += result.Failed;
            items.AddRange(result.Items);
            destinationRoot ??= result.DestinationRoot;
            error ??= result.Error;
        }

        var all = new DuplicateCleanupResult(moved, failed, destinationRoot, items, error);
        if (moved > 0) Notify(all);
        return all;
    }

    private static async Task<DuplicateCleanupResult> CleanFolderCoreAsync(
        string gameFolder,
        CancellationToken ct)
    {
        if (!Directory.Exists(gameFolder))
            return new DuplicateCleanupResult(0, 0, null, Array.Empty<DuplicateCleanupItem>());

        var destinationRoot = GetDestinationRoot();
        if (destinationRoot is null)
            return new DuplicateCleanupResult(
                0, 0, null, Array.Empty<DuplicateCleanupItem>(), "找不到桌面目录");

        var groups = Directory.EnumerateFiles(
                gameFolder, "*", SearchOption.TopDirectoryOnly)
            .Where(GalleryScanner.IsSupportedImage)
            .GroupBy(
                path => Path.GetFileNameWithoutExtension(path),
                StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .ToList();

        if (groups.Count == 0)
            return new DuplicateCleanupResult(0, 0, destinationRoot, Array.Empty<DuplicateCleanupItem>());

        var moved = 0;
        var failed = 0;
        var items = new List<DuplicateCleanupItem>();
        var targetFolder = Path.Combine(destinationRoot, Path.GetFileName(gameFolder));

        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();

            var files = group
                .Select(path => new { Path = path, Info = new FileInfo(path) })
                .Where(x => x.Info.Exists)
                .ToList();
            if (files.Count < 2) continue;

            // 文件还在写入时不要动它；下一次整理再处理。
            if (files.Any(x => DateTime.UtcNow - x.Info.LastWriteTimeUtc < StableTime))
                continue;

            var keep = files
                .OrderByDescending(x => x.Info.Length)
                .ThenBy(x => ExtensionRank(x.Path))
                .First();

            foreach (var duplicate in files.Where(x => !ReferenceEquals(x, keep)))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    Directory.CreateDirectory(targetFolder);
                    var destination = UniquePath(
                        targetFolder, Path.GetFileName(duplicate.Path));

                    await ArchiveStore.ArchiveLock.WaitAsync(ct);
                    try
                    {
                        MoveFile(duplicate.Path, destination);
                    }
                    finally
                    {
                        ArchiveStore.ArchiveLock.Release();
                    }

                    moved++;
                    items.Add(new DuplicateCleanupItem(duplicate.Path, destination));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception)
                {
                    failed++;
                }
            }
        }

        return new DuplicateCleanupResult(moved, failed, destinationRoot, items);
    }

    private static string? GetDestinationRoot()
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop))
            desktop = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop");

        if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop))
            return null;

        return Path.Combine(desktop, DesktopFolderName);
    }

    private static int ExtensionRank(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => 0,
            ".avif" => 1,
            ".webp" => 2,
            ".bmp" => 3,
            ".gif" => 4,
            ".jpg" => 5,
            ".jpeg" => 6,
            _ => 7,
        };

    private static string UniquePath(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        if (!File.Exists(path)) return path;

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        var index = 2;
        do
        {
            path = Path.Combine(directory, $"{stem}__{index++}{extension}");
        } while (File.Exists(path));

        return path;
    }

    private static void MoveFile(string source, string destination)
    {
        try
        {
            File.Move(source, destination);
        }
        catch (IOException)
        {
            // 跨盘移动：复制到目标后再删除源文件；任一步失败都保留源文件。
            var temp = destination + ".part";
            try
            {
                File.Copy(source, temp, overwrite: false);
                File.Move(temp, destination);
                File.Delete(source);
            }
            catch
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                throw;
            }
        }
    }

    private static void Notify(DuplicateCleanupResult result)
    {
        try { Cleaned?.Invoke(result); } catch { }
    }
}
