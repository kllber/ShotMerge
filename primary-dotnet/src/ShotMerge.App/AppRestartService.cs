using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace ShotMerge.App;

/// <summary>
/// 从软件安装位置重新启动。新进程带 --restart-wait，会等待旧实例释放锁。
/// 不改变工作目录；绿色版数据目录仍然按新 exe 的位置计算。
/// </summary>
public static class AppRestartService
{
    public static bool TryRestart(out string? error)
    {
        error = null;
        try
        {
            var processPath = Environment.ProcessPath;
            var entry = Assembly.GetEntryAssembly()?.Location;
            var info = new ProcessStartInfo
            {
                UseShellExecute = true,
                WorkingDirectory = AppContext.BaseDirectory,
            };

            if (!string.IsNullOrWhiteSpace(processPath) &&
                !Path.GetFileNameWithoutExtension(processPath)
                    .Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                info.FileName = processPath;
                info.Arguments = "--restart-wait";
            }
            else if (!string.IsNullOrWhiteSpace(entry))
            {
                info.FileName = processPath ?? "dotnet";
                info.Arguments = $"\"{entry}\" --restart-wait";
            }
            else
            {
                error = "找不到启动程序路径。";
                return false;
            }

            Process.Start(info);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
