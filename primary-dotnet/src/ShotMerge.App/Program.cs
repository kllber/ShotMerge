using Avalonia;
using ShotMerge.Server;

namespace ShotMerge.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        var restartWait = args.Any(a =>
            a.Equals("--restart-wait", StringComparison.OrdinalIgnoreCase));

        // 单实例：重启时新进程短暂等待旧进程释放锁。
        if (!SingleInstance.TryAcquire(restartWait ? 30000 : 0, out var lockError))
        {
            AppLog.Error("无法获得单实例锁：" + lockError);
            Console.Error.WriteLine("[ShotMerge] " + lockError);
            return;
        }

        // 开机自启动：默认开启；软件内关闭后保持关闭。开发模式不写注册表，
        // 避免在开发机上留下指向 bin 目录的启动项。
        if (AppConfig.IsDevelopment)
        {
            AppLog.Info("开发模式：跳过开机自启动注册");
        }
        else if (AutoStartService.IsSupported)
        {
            var autoStart = AppConfig.Settings.AutoStart ?? true;
            if (!AutoStartService.Reconcile(autoStart, out var autoStartError))
                AppLog.Warn("开机自启动同步失败：" + autoStartError);
        }

        // 首次发布版启动时创建桌面快捷方式；之后只检查一个标记文件，不占用后台资源。
        EnsureFirstRunDesktopShortcut();

        // 后台接收服务随应用启动；异常只记录，不影响 UI 与系统。
        ServerRuntime.Start();

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            // 先等 Kestrel/自动整理释放端口，再释放单实例锁；这样应用重启不会端口冲突。
            // 如果停止流程卡住，最多等 8 秒，然后强制结束进程，避免留下“服务已停但仍占锁”的僵尸进程。
            AppLog.Info("UI 已关闭，开始停止接收服务");
            try
            {
                var stopTask = ServerRuntime.StopAsync();
                if (stopTask.Wait(TimeSpan.FromSeconds(8)))
                {
                    AppLog.Info("接收服务已停止，准备退出进程");
                }
                else
                {
                    AppLog.Warn("接收服务停止超时，强制结束进程");
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("停止接收服务失败，强制结束进程", ex);
            }

            SingleInstance.Release();
            AppLog.Info("单实例锁已释放，进程退出");
            Environment.Exit(0);
        }
    }


    private static void EnsureFirstRunDesktopShortcut()
    {
        if (AppConfig.IsDevelopment) return;
        if (!OperatingSystem.IsWindows()) return;

        try
        {
            var data = Path.Combine(AppConfig.DataRoot, "data");
            Directory.CreateDirectory(data);
            var marker = Path.Combine(data, ".desktop-shortcut-created");
            if (File.Exists(marker)) return;

            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe) ||
                Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var icon = Path.Combine(AppContext.BaseDirectory, "ShotMerge.ico");
            if (DesktopShortcutService.TryCreateOrRepair(exe, icon, out var error))
            {
                File.WriteAllText(marker, DateTime.UtcNow.ToString("O"));
                AppLog.Info("首次启动：已创建桌面快捷方式");
            }
            else
            {
                AppLog.Warn("首次启动：创建桌面快捷方式失败：" + error);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("首次启动：创建桌面快捷方式异常：" + ex.Message);
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
