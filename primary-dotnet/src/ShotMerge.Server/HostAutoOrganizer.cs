using System.Collections.Concurrent;
using ShotMerge.Core;

namespace ShotMerge.Server;

/// <summary>
/// 主机端自动整理：
/// - FileSystemWatcher 监听新截图（事件驱动，空闲不轮询）；
/// - 记录截图里的 AppID；
/// - 等**当前这款游戏**退出后，只把这些新文件移进已有 `游戏名_AppID` 文件夹，
///   没有文件夹时新建 `未查询到游戏名_AppID`，随后联网/本地清单补名字；
/// - 同一款游戏运行时绝不移动它的文件；其他游戏在跑不阻止（避免 Wallpaper Engine 等永久阻塞）；
/// - 另有低频安全扫描，防止监听漏事件。
/// </summary>
public sealed class HostAutoOrganizer : IDisposable
{
    public static event Action? Organized;

    private static readonly TimeSpan QuietFallback = TimeSpan.FromSeconds(
        int.TryParse(Environment.GetEnvironmentVariable("SHOTMERGE_AUTO_QUIET_SECONDS"), out var s)
            ? s
            : 10);

    private static readonly TimeSpan SafetyScanInterval = TimeSpan.FromSeconds(
        int.TryParse(Environment.GetEnvironmentVariable("SHOTMERGE_AUTO_SCAN_SECONDS"), out var s)
            ? s
            : 15);

    private static readonly TimeSpan FileStableTime = TimeSpan.FromSeconds(2);

    private readonly string _root;
    private readonly ConcurrentDictionary<long, PendingInfo> _pending = new();

    private FileSystemWatcher? _watcher;
    private Task? _loop;
    private GameNameResolver? _resolver;
    private DateTime _lastEventUtc = DateTime.MinValue;
    private DateTime _lastSafetyScanUtc = DateTime.MinValue;
    private DateTime _lastWaitLogUtc = DateTime.MinValue;

    private sealed class PendingInfo
    {
        public DateTime LastEventUtc { get; set; }
    }

    public HostAutoOrganizer(string root)
    {
        _root = Path.GetFullPath(root);
    }

    public void Start(CancellationToken ct)
    {
        if (!Directory.Exists(_root)) Directory.CreateDirectory(_root);

        _watcher = new FileSystemWatcher(_root, "*.*")
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        _watcher.Created += (_, e) => Track(e.FullPath);
        _watcher.Renamed += (_, e) => Track(e.FullPath);
        _watcher.Error += (_, e) =>
            AppLog.Error($"截图监听异常（安全扫描会兜底）：{e.GetException().Message}");
        _watcher.EnableRaisingEvents = true;

        AppLog.Info($"自动整理启动: root={_root}, auto={AppConfig.AutoOrganize}");

        _loop = Task.Run(() => LoopAsync(ct), ct);

        // 启动后在后台补全已有的“未查询到游戏名_AppID”文件夹。
        _ = Task.Run(() => BackfillUnknownFoldersAsync(ct), ct);
    }

    private void Track(string path)
    {
        try
        {
            var name = Path.GetFileName(path);
            if (!ScreenshotName.TryParse(name, out var appId)) return;
            if (!File.Exists(path)) return;

            _pending.AddOrUpdate(
                appId,
                _ =>
                {
                    AppLog.Info($"检测到新截图：{name}（AppID {appId}）");
                    return new PendingInfo { LastEventUtc = DateTime.UtcNow };
                },
                (_, info) =>
                {
                    info.LastEventUtc = DateTime.UtcNow;
                    return info;
                });

            _lastEventUtc = DateTime.UtcNow;
        }
        catch
        {
            // 监听回调不抛异常
        }
    }

    private bool ShouldWaitForGame(long appId, PendingInfo pending)
    {
        // 只判断“当前这个 AppID”是否在运行。
        // 旧逻辑是“任何 Steam 游戏在跑就等待”，会被 Wallpaper Engine / SteamVR 等
        // steamapps\common 下的常驻程序永久挡住，导致截图永远不整理。
        var processRunning = SteamGameLibrary.IsAppRunning(appId);
        if (processRunning == true)
        {
            LogWait(appId, "游戏进程仍在运行");
            return true;
        }
        if (processRunning == false) return false;

        // 进程检测不可用（没有本地 Steam 清单/枚举失败）时，退回该 AppID 的注册表状态。
        var registryRunning = SteamGameState.IsRunning(appId);
        if (registryRunning == true)
        {
            LogWait(appId, "Steam 注册表显示仍在运行");
            return true;
        }
        if (registryRunning == false) return false;

        // 完全拿不到状态：最后一张截图后静默一段时间再整理。
        if (DateTime.UtcNow - pending.LastEventUtc < QuietFallback)
        {
            LogWait(appId, "状态未知，静默兜底");
            return true;
        }

        return false;
    }

    private bool IsGameRunningForSafety(long appId)
    {
        var processRunning = SteamGameLibrary.IsAppRunning(appId);
        if (processRunning is not null) return processRunning.Value;
        return SteamGameState.IsRunning(appId) == true;
    }

    private void LogWait(long appId, string reason)
    {
        var now = DateTime.UtcNow;
        if (now - _lastWaitLogUtc < TimeSpan.FromSeconds(10)) return;
        _lastWaitLogUtc = now;
        AppLog.Info($"自动整理等待：appId={appId}（{reason}）");
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            // 每一轮单独捕获异常：一次失败不能把整个自动整理循环杀死。
            try
            {
                await Task.Delay(1000, ct);

                if (!AppConfig.AutoOrganize) continue;

                if (_pending.IsEmpty)
                {
                    // 安全扫描：防止 FileSystemWatcher 漏事件。
                    // 先推进时间，保证一次异常不会把后续扫描永久挡住。
                    if (DateTime.UtcNow - _lastSafetyScanUtc < SafetyScanInterval) continue;
                    _lastSafetyScanUtc = DateTime.UtcNow;

                    // SafetyScanAsync 会先检查有没有新截图；没有新截图时连进程都不枚举。
                    await SafetyScanAsync(ct);
                    continue;
                }

                // 新文件可能还在写入；稍微等一下。
                if (DateTime.UtcNow - _lastEventUtc < TimeSpan.FromMilliseconds(1500)) continue;

                foreach (var pair in _pending.ToArray())
                {
                    ct.ThrowIfCancellationRequested();

                    var appId = pair.Key;
                    var pending = pair.Value;

                    if (ShouldWaitForGame(appId, pending)) continue;

                    try
                    {
                        await OrganizeAppAsync(appId, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        AppLog.Error($"自动整理失败：appId={appId}", ex);
                    }

                    _pending.TryRemove(appId, out _);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                AppLog.Error("自动整理循环异常（将继续运行）", ex);
            }
        }
    }

    private async Task SafetyScanAsync(CancellationToken ct)
    {
        if (!Directory.Exists(_root)) return;

        // 先做一次很轻的目录扫描；没有新截图就直接返回，待机时不做进程枚举。
        var appIds = new HashSet<long>();
        foreach (var path in Directory.GetFiles(_root, "*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(path);
            if (!ScreenshotName.TryParse(name, out var appId)) continue;

            var info = new FileInfo(path);
            if (DateTime.UtcNow - info.LastWriteTimeUtc < FileStableTime) continue;

            appIds.Add(appId);
        }

        if (appIds.Count == 0) return;

        AppLog.Info($"安全扫描发现 {appIds.Count} 个待整理 AppID");

        foreach (var appId in appIds)
        {
            ct.ThrowIfCancellationRequested();

            if (IsGameRunningForSafety(appId))
            {
                LogWait(appId, "安全扫描发现游戏仍在运行");
                continue;
            }

            await OrganizeAppAsync(appId, ct);
        }
    }

    private async Task BackfillUnknownFoldersAsync(CancellationToken ct)
    {
        try
        {
            // 等启动/监听稳定后再做，避免和刚启动的整理/上传抢锁。
            await Task.Delay(3000, ct);
            if (!Directory.Exists(_root)) return;

            var changed = false;
            foreach (var dir in Directory.GetDirectories(_root))
            {
                ct.ThrowIfCancellationRequested();

                var folderName = Path.GetFileName(dir);
                if (!Naming.TryParseAppId(folderName, out var appId)) continue;

                var suffix = "_" + appId;
                if (!folderName.EndsWith(suffix, StringComparison.Ordinal)) continue;
                if (!string.Equals(
                        folderName[..^suffix.Length],
                        Naming.UnknownGamePrefix,
                        StringComparison.Ordinal))
                {
                    continue;
                }

                _resolver ??= new GameNameResolver();
                string? gameName;
                try
                {
                    gameName = await _resolver.ResolveAsync(appId, ct);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    AppLog.Warn($"启动补名失败：appId={appId} {ex.Message}");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(gameName)) continue;

                var target = Path.Combine(_root, Naming.BuildFolderName(gameName, appId));
                if (Directory.Exists(target)) continue;

                await ArchiveStore.ArchiveLock.WaitAsync(ct);
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    Directory.Move(dir, target);
                    changed = true;
                    AppLog.Info(
                        $"启动补名：{folderName} -> {Path.GetFileName(target)}");
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"启动补名失败：{folderName} {ex.Message}");
                }
                finally
                {
                    ArchiveStore.ArchiveLock.Release();
                }
            }

            if (changed)
            {
                try { Organized?.Invoke(); } catch { }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error("启动补名异常", ex);
        }
    }

    private async Task OrganizeAppAsync(long appId, CancellationToken ct)
    {
        var archive = new ArchiveStore(_root);
        var moved = 0;
        var failed = 0;

        // 扫描根目录第一层（通常只剩新截图），只处理当前 AppID。
        var files = Directory.GetFiles(_root, "*", SearchOption.TopDirectoryOnly);
        var appFiles = files.Where(path =>
        {
            var name = Path.GetFileName(path);
            return ScreenshotName.TryParse(name, out var fileAppId) && fileAppId == appId;
        }).ToList();

        if (appFiles.Count == 0) return;

        var recordId = TransferCenter.Add(
            TransferKind.Organize,
            AppConfig.DeviceName,
            $"整理 AppID {appId}",
            $"{appFiles.Count} 个文件",
            TransferState.Running);

        var processed = 0;

        foreach (var path in appFiles)
        {
            ct.ThrowIfCancellationRequested();
            processed++;
            var name = Path.GetFileName(path);

            try
            {
                var info = new FileInfo(path);
                if (DateTime.UtcNow - info.LastWriteTimeUtc < FileStableTime)
                    continue;

                var folder = archive.FindGameFolder(appId)
                             ?? archive.GetOrCreateGameFolder(appId, null);
                var dest = Path.Combine(folder, name);

                await ArchiveStore.ArchiveLock.WaitAsync(ct);
                try
                {
                    if (File.Exists(dest))
                    {
                        var existingHash = await Hashing.Sha256FileAsync(dest, ct);
                        var incomingHash = await Hashing.Sha256FileAsync(path, ct);

                        if (existingHash.Equals(incomingHash, StringComparison.OrdinalIgnoreCase))
                        {
                            MoveToQuarantine(path, "_重复");
                            AppLog.Info($"自动整理：重复文件已放入 _重复：{name}");
                        }
                        else
                        {
                            MoveToQuarantine(path, "_冲突");
                            AppLog.Warn($"自动整理：同名不同内容，已放入 _冲突：{name}");
                        }
                        continue;
                    }

                    Directory.CreateDirectory(folder);
                    File.Move(path, dest);
                    moved++;
                }
                finally
                {
                    ArchiveStore.ArchiveLock.Release();
                }
            }
            catch (Exception ex)
            {
                failed++;
                AppLog.Error($"自动整理失败：{path}", ex);
            }
            finally
            {
                TransferCenter.Update(
                    recordId,
                    TransferState.Running,
                    processed * 100.0 / appFiles.Count);
            }
        }

        if (moved > 0 || failed > 0)
            AppLog.Info($"自动整理：appId={appId}, moved={moved}, failed={failed}");

        TransferCenter.Update(
            recordId,
            failed > 0 && moved == 0 ? TransferState.Failed : TransferState.Completed,
            100,
            $"移动 {moved} 张，失败 {failed}");

        if (moved > 0)
        {
            await BackfillNameAsync(appId, ct);
            try
            {
                var folder = new ArchiveStore(_root).FindGameFolder(appId);
                if (folder is not null)
                {
                    var cleanup = await DuplicateScreenshotCleaner.CleanFolderAsync(folder, ct);
                    if (cleanup.Moved > 0 || cleanup.Failed > 0)
                        AppLog.Info(
                            $"压缩重复截图清理：appId={appId}，移动 {cleanup.Moved}，失败 {cleanup.Failed}");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // 压缩重复图清理失败不影响刚完成的整理。
                AppLog.Warn($"自动整理后的重复截图清理失败：appId={appId} {ex.Message}");
            }
            try { Organized?.Invoke(); } catch { }
        }
    }

    private void MoveToQuarantine(string path, string folderName)
    {
        try
        {
            var dir = Path.Combine(_root, folderName);
            Directory.CreateDirectory(dir);

            var name = Path.GetFileName(path);
            var dest = Path.Combine(dir, name);

            // 绝不删除后来者：同名时追加时间戳/序号。
            // 旧实现对 _冲突 同名直接 File.Delete，会丢掉冲突版本（数据安全问题）。
            if (File.Exists(dest))
            {
                var stem = Path.GetFileNameWithoutExtension(name);
                var ext = Path.GetExtension(name);
                dest = Path.Combine(
                    dir,
                    $"{stem}_{DateTime.UtcNow:yyyyMMddHHmmssfff}{ext}");

                var n = 1;
                while (File.Exists(dest))
                {
                    dest = Path.Combine(
                        dir,
                        $"{stem}_{DateTime.UtcNow:yyyyMMddHHmmssfff}_{n++}{ext}");
                }
            }

            File.Move(path, dest);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"移入 {folderName} 失败：{path} {ex.Message}");
        }
    }

    private async Task BackfillNameAsync(long appId, CancellationToken ct)
    {
        var archive = new ArchiveStore(_root);
        var folder = archive.FindGameFolder(appId);
        if (folder is null) return;

        var folderName = Path.GetFileName(folder);
        var suffix = "_" + appId;
        if (!folderName.EndsWith(suffix, StringComparison.Ordinal)) return;

        var namePart = folderName[..^suffix.Length];
        if (!string.Equals(namePart, Naming.UnknownGamePrefix, StringComparison.Ordinal))
            return;

        _resolver ??= new GameNameResolver();
        var gameName = await _resolver.ResolveAsync(appId, ct);
        if (string.IsNullOrWhiteSpace(gameName)) return;

        var target = Path.Combine(_root, Naming.BuildFolderName(gameName, appId));
        if (Directory.Exists(target)) return;

        await ArchiveStore.ArchiveLock.WaitAsync(ct);
        try
        {
            Directory.Move(folder, target);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"自动补名失败：{folderName} {ex.Message}");
        }
        finally
        {
            ArchiveStore.ArchiveLock.Release();
        }
    }

    public void Dispose()
    {
        try { _watcher?.Dispose(); } catch { }
        try { _resolver?.Dispose(); } catch { }
    }
}
