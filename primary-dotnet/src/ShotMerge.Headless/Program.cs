using ShotMerge.Core;
using ShotMerge.Server;

var argSet = new HashSet<string>(args, StringComparer.OrdinalIgnoreCase);
var organizeOnly = argSet.Contains("--organize");
var listOnly = argSet.Contains("--list");
var dryRun = argSet.Contains("--dry-run");

var resolveIndex = Array.FindIndex(args, a => a.Equals("--resolve", StringComparison.OrdinalIgnoreCase));
if (resolveIndex >= 0 && resolveIndex + 1 < args.Length &&
    long.TryParse(args[resolveIndex + 1], out var resolveAppId))
{
    using var resolver = new GameNameResolver();
    var name = await resolver.ResolveAsync(resolveAppId, CancellationToken.None);
    Console.WriteLine($"{resolveAppId} -> {name ?? "未查询到"}");
    return;
}

var parseIndex = Array.FindIndex(args, a => a.Equals("--parse", StringComparison.OrdinalIgnoreCase));
if (parseIndex >= 0 && parseIndex + 1 < args.Length)
{
    var fileName = args[parseIndex + 1];
    if (ScreenshotName.TryParse(fileName, out var parsedAppId, out var parsedTime))
        Console.WriteLine($"{fileName} -> appId={parsedAppId}, time={parsedTime:yyyy-MM-dd HH:mm:ss}");
    else
        Console.WriteLine($"{fileName} -> 不是可识别的截图文件名");
    return;
}

var groupsIndex = Array.FindIndex(args, a => a.Equals("--groups", StringComparison.OrdinalIgnoreCase));
if (groupsIndex >= 0)
{
    var root = Path.GetFullPath(AppConfig.ScreenshotRoot);
    foreach (var group in GalleryScanner.Scan(root))
    {
        Console.WriteLine($"{group.GameName} ({group.AppId}) {group.Count} 张 folder={group.FolderPath}");
        foreach (var f in group.Files)
            Console.WriteLine("  " + Path.GetFileName(f));
    }
    return;
}

if (listOnly)
{
    var root = Path.GetFullPath(AppConfig.ScreenshotRoot);
    var work = Path.GetFullPath(AppConfig.WorkRoot);
    var sources = SourceRegistry.Load(work, root);
    var groups = GalleryScanner.Scan(root);

    foreach (var g in groups)
    {
        var device = g.CoverPath is null ? AppConfig.DeviceName : (sources.Get(g.CoverPath) ?? AppConfig.DeviceName);
        Console.WriteLine(
            $"{g.GameName} ({g.AppId})  {g.Count} 张  " +
            $"最新 {g.Latest:yyyy-MM-dd HH:mm:ss}  来源 {device}");
    }

    Console.WriteLine($"共 {groups.Count} 个游戏");
    return;
}

if (organizeOnly)
{
    var progress = new Progress<OrganizeItem>(i =>
    {
        var dest = i.Destination is null ? "" : $" -> {i.Destination}";
        var reason = i.Reason is null ? "" : $" ({i.Reason})";
        Console.WriteLine($"[{i.Action}] {Path.GetFileName(i.Source)}{dest}{reason}");
    });

    var summary = await Bootstrap.OrganizeAsync(dryRun, progress, CancellationToken.None);
    Console.WriteLine(
        $"整理完成：moved={summary.Moved} planned={summary.Planned} " +
        $"renamed={summary.Renamed} dup={summary.Duplicates} conflict={summary.Conflicts} " +
        $"skipped={summary.Skipped} failed={summary.Failed}");
    return;
}

Console.WriteLine($"[ShotMerge] data   = {AppConfig.DataRoot}");
Console.WriteLine($"[ShotMerge] root   = {AppConfig.ScreenshotRoot}");
Console.WriteLine($"[ShotMerge] listen = {AppConfig.ListenAddress}:{AppConfig.Port}");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

try
{
    await ServerHost.RunAsync(cts.Token);
}
catch (OperationCanceledException)
{
    AppLog.Info("stopped");
    Console.WriteLine("[ShotMerge] stopped");
}
catch (IOException ex)
{
    AppLog.Error("启动失败（端口可能被占用）", ex);
    Console.Error.WriteLine($"[ShotMerge] 启动失败（端口可能被占用）：{ex.Message}");
    Environment.ExitCode = 1;
}
