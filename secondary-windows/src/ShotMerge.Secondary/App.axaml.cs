using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace ShotMerge.Secondary;

public partial class App : Application
{
    public static ConfigStore ConfigStore { get; private set; } = null!;
    public static StateStore StateStore { get; private set; } = null!;
    public static UploadService Service { get; private set; } = null!;
    public static bool IsExiting { get; private set; }
    public static bool IsAutoStartLaunch { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public static void SetRuntime(
        ConfigStore configStore,
        StateStore stateStore,
        UploadService service)
    {
        ConfigStore = configStore;
        StateStore = stateStore;
        Service = service;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // 最后一道保险：单个 UI 事件异常只记录日志，不让整个次端闪退。
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            SecondaryLog.Error("界面未处理异常", e.Exception);
            e.Handled = true;
        };

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow(ConfigStore, StateStore, Service);
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            desktop.ShutdownRequested += (_, _) => IsExiting = true;
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void OnTrayOpen(object? sender, EventArgs e) => ShowMainWindow();

    private async void OnTrayPause(object? sender, EventArgs e)
    {
        try
        {
            await Service.SetPausedAsync(!ConfigStore.Config.Paused);
        }
        catch (Exception ex)
        {
            SecondaryLog.Warn("托盘暂停切换失败：" + ex.Message);
        }
    }

    private async void OnTrayUpload(object? sender, EventArgs e)
    {
        try { await Service.ManualUploadAsync(); }
        catch (Exception ex) { SecondaryLog.Warn("托盘手动上传失败：" + ex.Message); }
    }

    private void OnTrayExit(object? sender, EventArgs e) => RequestExit();

    public static void RequestExit()
    {
        IsExiting = true;
        if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
        else
            Environment.Exit(0);
    }

    private static void ShowMainWindow()
    {
        if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
            desktop.MainWindow is { } window)
        {
            window.Show();
            window.WindowState = WindowState.Normal;
            window.Activate();
            if (window is MainWindow main) main.NotifyShown();
        }
    }
}
