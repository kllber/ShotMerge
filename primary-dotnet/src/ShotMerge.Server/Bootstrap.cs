using ShotMerge.Core;

namespace ShotMerge.Server;

/// <summary>主机启动辅助：整理历史平铺截图。</summary>
public static class Bootstrap
{
    public static async Task<OrganizeSummary> OrganizeAsync(
        bool dryRun,
        IProgress<OrganizeItem>? progress,
        CancellationToken ct)
    {
        var guard = new SafetyGuard(AppConfig.DataRoot, AppConfig.AllowExternalRoot);
        var root = Path.GetFullPath(AppConfig.ScreenshotRoot);
        guard.EnsureWritable(root);

        var topLevel = Directory.Exists(root)
            ? Directory.GetFiles(root, "*", SearchOption.TopDirectoryOnly).Length
            : 0;
        var subFolders = Directory.Exists(root)
            ? Directory.GetDirectories(root, "*", SearchOption.TopDirectoryOnly).Length
            : 0;

        AppLog.Info(
            $"整理开始: root={root}, 顶层文件={topLevel}, 子文件夹={subFolders}, dryRun={dryRun}");

        var recordId = TransferCenter.Add(
            TransferKind.Organize,
            AppConfig.DeviceName,
            "整理历史截图",
            $"顶层 {topLevel} 个文件",
            TransferState.Running);

        if (topLevel == 0 && subFolders > 0)
        {
            AppLog.Warn(
                "整理只处理根目录第一层的平铺文件；检测到子文件夹。请确认选择的是 Steam 外部副本目录，而不是 userdata/screenshots 目录。");
        }

        using var resolver = new GameNameResolver();
        var organizer = new Organizer(root, resolver.ResolveAsync);

        try
        {
            // 放到后台线程执行，避免大量文件时阻塞界面。
            var summary = await Task.Run(() => organizer.RunAsync(dryRun, progress, ct), ct);

            // 手动整理后顺带处理同基名的多种扩展名；只移动较小的压缩重复图。
            if (!dryRun)
            {
                try
                {
                    var cleanup = await DuplicateScreenshotCleaner.CleanAllAsync(root, ct);
                    if (cleanup.Moved > 0 || cleanup.Failed > 0)
                        AppLog.Info(
                            $"压缩重复截图清理：移动 {cleanup.Moved}，失败 {cleanup.Failed}，目录 {cleanup.DestinationRoot ?? "-"}");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    AppLog.Warn("手动整理后的压缩重复截图清理失败：" + ex.Message);
                }
            }

            AppLog.Info(
                $"整理完成: moved={summary.Moved}, renamed={summary.Renamed}, " +
                $"dup={summary.Duplicates}, conflict={summary.Conflicts}, " +
                $"skipped={summary.Skipped}, failed={summary.Failed}");

            TransferCenter.Update(
                recordId,
                TransferState.Completed,
                100,
                $"移动 {summary.Moved}，重命名 {summary.Renamed}，失败 {summary.Failed}");

            return summary;
        }
        catch (OperationCanceledException)
        {
            TransferCenter.Update(recordId, TransferState.Failed, 100, "已取消");
            AppLog.Info("整理已取消");
            throw;
        }
        catch (Exception ex)
        {
            TransferCenter.Update(recordId, TransferState.Failed, 100, "整理异常");
            AppLog.Error("整理异常", ex);
            throw;
        }
    }
}
