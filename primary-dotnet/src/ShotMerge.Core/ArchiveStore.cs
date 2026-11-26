namespace ShotMerge.Core;

public enum CommitOutcome
{
    Added,
    Duplicate,
    Conflict,
}

public sealed record CommitResult(CommitOutcome Outcome, string Path);

/// <summary>
/// 主机端归档与落盘。规则：
/// - 一个 AppID 只对应一个文件夹（按末尾 _AppID 匹配已有目录）；
/// - 文件名原样保留；
/// - 先写临时文件 → 校验哈希 → 原子重命名，绝不让半截文件进入正式目录；
/// - 绝不静默覆盖；
/// - 支持工作目录与截图目录不在同一个盘（跨盘复制后再原子改名）。
/// </summary>
public sealed class ArchiveStore
{
    /// <summary>进程内归档锁：上传落盘与历史整理互斥，避免同时操作同一目标。</summary>
    public static SemaphoreSlim ArchiveLock { get; } = new(1, 1);

    public string Root { get; }

    public ArchiveStore(string root) => Root = Path.GetFullPath(root);

    public string? FindGameFolder(long appId)
    {
        if (!Directory.Exists(Root)) return null;

        foreach (var dir in Directory.EnumerateDirectories(Root))
        {
            if (Naming.TryParseAppId(Path.GetFileName(dir), out var id) && id == appId)
                return dir;
        }

        return null;
    }

    /// <summary>
    /// AppID 7 是 Steam 系统界面截图，不是普通游戏。把已有的任意 `*_7`
    /// 文件夹改成固定的 `steam系统界面截图_7`。调用方必须持有 ArchiveLock。
    /// </summary>
    public string? EnsureSpecialFolderName(long appId)
    {
        if (appId != Naming.SteamShellAppId) return null;
        var existing = FindGameFolder(appId);
        if (existing is null) return null;

        var target = Path.Combine(Root, Naming.BuildFolderName(null, appId));
        if (string.Equals(
                Path.GetFullPath(existing).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            return target;
        }

        if (Directory.Exists(target)) return target;

        try
        {
            Directory.Move(existing, target);
            return target;
        }
        catch
        {
            return existing;
        }
    }

    public string GetOrCreateGameFolder(long appId, string? gameName)
    {
        var existing = FindGameFolder(appId);
        if (existing is not null) return existing;

        Directory.CreateDirectory(Root);
        var path = Path.Combine(Root, Naming.BuildFolderName(gameName, appId));
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>把已落盘的临时文件提交到归档目录（校验哈希、判重、冲突不覆盖）。</summary>
    public async Task<CommitResult> CommitFromTempAsync(
        long appId,
        string? gameName,
        string originalName,
        string tempPath,
        string expectedSha256,
        CancellationToken ct)
    {
        await ArchiveLock.WaitAsync(ct);
        try
        {
            var folder = GetOrCreateGameFolder(appId, gameName);
            var safeName = Path.GetFileName(originalName);
            var finalPath = Path.Combine(folder, safeName);

            if (File.Exists(finalPath))
            {
                var existing = await Hashing.Sha256FileAsync(finalPath, ct);
                TryDelete(tempPath);
                return existing.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase)
                    ? new CommitResult(CommitOutcome.Duplicate, finalPath)
                    : new CommitResult(CommitOutcome.Conflict, finalPath);
            }

            var actual = await Hashing.Sha256FileAsync(tempPath, ct);
            if (!actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(tempPath);
                throw new InvalidDataException("hash mismatch");
            }

            try
            {
                File.Move(tempPath, finalPath);
            }
            catch (IOException)
            {
                // 跨盘或无法直接移动：复制到目标目录内的临时文件，再原子改名。
                var destTemp = finalPath + ".part";
                try
                {
                    await using (var src = new FileStream(
                        tempPath, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true))
                    await using (var dst = new FileStream(
                        destTemp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    {
                        await src.CopyToAsync(dst, ct);
                        await dst.FlushAsync(ct);
                        dst.Flush(flushToDisk: true);
                    }

                    File.Move(destTemp, finalPath);
                    TryDelete(tempPath);
                }
                catch
                {
                    TryDelete(destTemp);
                    throw;
                }
            }

            return new CommitResult(CommitOutcome.Added, finalPath);
        }
        finally
        {
            ArchiveLock.Release();
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* 清理失败不影响主流程 */ }
    }
}
