namespace ShotMerge.Core;

public enum OrganizeAction
{
    Moved,
    Planned,
    Duplicate,
    Conflict,
    Renamed,
    Skipped,
    Failed,
}

public sealed record OrganizeItem(
    string Source,
    string? Destination,
    OrganizeAction Action,
    string? Reason = null);

public sealed record OrganizeSummary(
    int Moved,
    int Planned,
    int Duplicates,
    int Conflicts,
    int Renamed,
    int Skipped,
    int Failed);

/// <summary>
/// 把根目录里平铺的截图整理进 `游戏名_AppID` 子文件夹。
/// 只处理根目录顶层的文件；已存在的子文件夹内容不会重复处理。
///
/// 性能策略：移动阶段完全不联网——先用 `未查询到游戏名_AppID` 建文件夹并移动，
/// 移动结束后再联网补全游戏名并重命名。这样几千张图也能立刻看到文件夹。
/// </summary>
public sealed class Organizer
{
    private readonly string _root;
    private readonly ArchiveStore _archive;
    private readonly Func<long, CancellationToken, Task<string?>> _resolveName;

    public Organizer(string root, Func<long, CancellationToken, Task<string?>> resolveName)
    {
        _root = Path.GetFullPath(root);
        _archive = new ArchiveStore(_root);
        _resolveName = resolveName;
    }

    public async Task<OrganizeSummary> RunAsync(
        bool dryRun,
        IProgress<OrganizeItem>? progress,
        CancellationToken ct)
    {
        int moved = 0, planned = 0, duplicates = 0, conflicts = 0, skipped = 0, failed = 0;

        if (!Directory.Exists(_root))
            return new OrganizeSummary(0, 0, 0, 0, 0, 0, 0);

        var folderCache = new Dictionary<long, string>();

        // 先取快照再移动：边枚举边移动会漏文件（Windows 尤其明显）。
        var candidates = Directory.GetFiles(_root, "*", SearchOption.TopDirectoryOnly);
        foreach (var path in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var fileName = Path.GetFileName(path);

            if (fileName.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith('.'))
            {
                skipped++;
                progress?.Report(new OrganizeItem(path, null, OrganizeAction.Skipped, "临时/隐藏文件"));
                continue;
            }

            if (!ScreenshotName.TryParse(fileName, out var appId))
            {
                skipped++;
                progress?.Report(new OrganizeItem(path, null, OrganizeAction.Skipped, "非截图命名"));
                continue;
            }

            try
            {
                if (!folderCache.TryGetValue(appId, out var folder) || string.IsNullOrEmpty(folder))
                {
                    // 已有同 AppID 文件夹就复用；没有就先用临时名字，绝不在这里等网络。
                    folder = _archive.FindGameFolder(appId)
                             ?? Path.Combine(_root, Naming.BuildFolderName(null, appId));
                    folderCache[appId] = folder;
                }

                await ArchiveStore.ArchiveLock.WaitAsync(ct);
                try
                {
                    var dest = Path.Combine(folder, fileName);

                    if (File.Exists(dest))
                    {
                        var h1 = await Hashing.Sha256FileAsync(path, ct);
                        var h2 = await Hashing.Sha256FileAsync(dest, ct);

                        if (h1.Equals(h2, StringComparison.OrdinalIgnoreCase))
                        {
                            duplicates++;
                            progress?.Report(new OrganizeItem(path, dest, OrganizeAction.Duplicate, "内容重复"));
                        }
                        else
                        {
                            conflicts++;
                            progress?.Report(new OrganizeItem(path, dest, OrganizeAction.Conflict, "同名不同内容"));
                        }
                        continue;
                    }

                    if (dryRun)
                    {
                        planned++;
                        progress?.Report(new OrganizeItem(path, dest, OrganizeAction.Planned));
                        continue;
                    }

                    Directory.CreateDirectory(folder);
                    File.Move(path, dest);
                    moved++;
                    progress?.Report(new OrganizeItem(path, dest, OrganizeAction.Moved));
                }
                finally
                {
                    ArchiveStore.ArchiveLock.Release();
                }
            }
            catch (Exception ex)
            {
                failed++;
                progress?.Report(new OrganizeItem(path, null, OrganizeAction.Failed, ex.Message));
            }
        }

        // 移动完成后再补全名字；断网时直接跳过，不阻塞。
        var renamed = dryRun
            ? 0
            : await BackfillUnknownNamesAsync(progress, ct);

        return new OrganizeSummary(moved, planned, duplicates, conflicts, renamed, skipped, failed);
    }

    /// <summary>只重命名“未查询到游戏名_AppID”的文件夹；玩家手动改过的名字不会动。</summary>
    private async Task<int> BackfillUnknownNamesAsync(
        IProgress<OrganizeItem>? progress,
        CancellationToken ct)
    {
        var renamed = 0;

        // 快照，避免重命名过程中目录枚举漏项。
        var directories = Directory.GetDirectories(_root);

        foreach (var dir in directories)
        {
            ct.ThrowIfCancellationRequested();

            var folderName = Path.GetFileName(dir);
            if (!Naming.TryParseAppId(folderName, out var appId)) continue;

            var suffix = "_" + appId;
            if (!folderName.EndsWith(suffix, StringComparison.Ordinal)) continue;

            var namePart = folderName[..^suffix.Length];
            if (!string.Equals(namePart, Naming.UnknownGamePrefix, StringComparison.Ordinal))
                continue;

            string? gameName;
            try
            {
                gameName = await _resolveName(appId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                progress?.Report(new OrganizeItem(dir, null, OrganizeAction.Failed, ex.Message));
                continue;
            }

            if (string.IsNullOrWhiteSpace(gameName)) continue;

            var target = Path.Combine(_root, Naming.BuildFolderName(gameName, appId));
            if (string.Equals(target, dir, StringComparison.OrdinalIgnoreCase)) continue;
            if (Directory.Exists(target)) continue;

            await ArchiveStore.ArchiveLock.WaitAsync(ct);
            try
            {
                Directory.Move(dir, target);
                renamed++;
                progress?.Report(new OrganizeItem(dir, target, OrganizeAction.Renamed));
            }
            catch (Exception ex)
            {
                progress?.Report(new OrganizeItem(dir, target, OrganizeAction.Failed, ex.Message));
            }
            finally
            {
                ArchiveStore.ArchiveLock.Release();
            }
        }

        return renamed;
    }
}
