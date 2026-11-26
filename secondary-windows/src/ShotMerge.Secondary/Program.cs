using Avalonia;

namespace ShotMerge.Secondary;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        App.IsAutoStartLaunch = args.Any(a =>
            a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));

        if (!SingleInstance.TryAcquire(out var lockError))
        {
            var message = "ShotMerge 次要机已经在运行。" + Environment.NewLine + lockError;
            SecondaryLog.Warn(message);
            NativeMessage.ShowError(message);
            return;
        }

        SecondaryPaths.Ensure();

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            SecondaryLog.Error("未观察到的后台任务异常", e.Exception);
            e.SetObserved();
        };

        ConfigStore? configStore = null;
        StateStore? stateStore = null;
        UploadService? service = null;

        try
        {
            configStore = new ConfigStore(SecondaryPaths.ConfigPath);
            stateStore = new StateStore(SecondaryPaths.StatePath);
            service = new UploadService(configStore, stateStore);
            App.SetRuntime(configStore, stateStore, service);

            // 只有已完成配置的发布版才在登录时注册；避免首次安装还没配置就被开机拉起。
            if (configStore.Config.SetupCompleted || !configStore.Config.StartWithWindows)
            {
                if (AutoStartService.CanRegister)
                {
                    if (!AutoStartService.Reconcile(
                            configStore.Config.StartWithWindows, out var autoStartError))
                        SecondaryLog.Warn("同步次端开机自启动失败：" + autoStartError);
                }
            }

            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (OperationCanceledException)
        {
            // 正常关闭/取消启动不应显示“启动失败”弹窗。
            SecondaryLog.Info("次端启动流程已取消");
        }
        catch (Exception ex)
        {
            SecondaryLog.Error("次端启动失败", ex);
            NativeMessage.ShowError("ShotMerge 次要机启动失败：" + ex.Message);
        }
        finally
        {
            try
            {
                var stopTask = service?.StopAsync() ?? Task.CompletedTask;
                if (!stopTask.Wait(TimeSpan.FromSeconds(8)))
                    SecondaryLog.Warn("次端停止超时，继续退出进程");
            }
            catch (Exception ex)
            {
                SecondaryLog.Warn("次端停止异常：" + ex.Message);
            }
            try { stateStore?.Dispose(); } catch { }
            SingleInstance.Release();
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
