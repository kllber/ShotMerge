using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using ShotMerge.Server;

namespace ShotMerge.App;

public partial class App : Application
{
    public static bool IsExiting { get; private set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow();
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            // 系统关机/注销时允许正常退出，不被“关闭到托盘”拦截。
            desktop.ShutdownRequested += (_, _) => IsExiting = true;
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void OnTrayOpen(object? sender, EventArgs e) => ShowMainWindow();

    private void OnTrayExit(object? sender, EventArgs e)
    {
        AppLog.Info("托盘退出：开始关闭");
        IsExiting = true;
        StartExitWatchdog();
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
        else
            Environment.Exit(0);
    }

    /// <summary>重启前标记为主动退出，并关闭当前 Avalonia 生命周期。</summary>
    public static void ShutdownForRestart()
    {
        AppLog.Info("应用重启：开始关闭旧实例");
        IsExiting = true;
        StartExitWatchdog();
        if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
        else
            Environment.Exit(0);
    }

    /// <summary>
    /// 最后一道保险：如果 Avalonia/Kestrel 的关闭流程卡住，最多等 12 秒就强制结束进程。
    /// 正常情况下进程会先退出，这个任务不会执行到。
    /// </summary>
    private static void StartExitWatchdog()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(12));
            AppLog.Warn("退出超时（12 秒），强制结束进程");
            Environment.Exit(0);
        });
    }

    private static void ShowMainWindow()
    {
        if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
            desktop.MainWindow is { } window)
        {
            window.Show();
            window.WindowState = WindowState.Normal;
            window.Activate();
        }
    }
}
