using System;
using System.IO;
using System.Reflection;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace ShotMerge.App;

/// <summary>
/// Windows 当前用户的开机自启动（登录后启动）管理。
///
/// 只写 HKCU 的 Run 启动项，不申请管理员权限、不写系统级注册表、不建服务。
/// 关闭时会删除 Run 值和 StartupApproved 记录，确保在软件内关闭后不会
/// 继续出现在 Windows 的“设置 → 应用 → 启动”里。
/// </summary>
public static class AutoStartService
{
    private const string RunKeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "ShotMerge";

    [SupportedOSPlatformGuard("windows")]
    public static bool IsSupported => OperatingSystem.IsWindows();

    /// <summary>启动项当前是否实际生效（Run 存在且没有被 Windows 标记为禁用）。</summary>
    [SupportedOSPlatform("windows")]
    public static bool IsEnabled()
    {
        if (!IsSupported) return false;

        try
        {
            var command = ReadRunCommand();
            if (string.IsNullOrWhiteSpace(command)) return false;
            return !IsApprovalDisabled();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 应用启动时同步一次：默认开启；软件内关闭后保持关闭；软件目录移动后更新路径。
    /// 如果用户在 Windows 设置里手动禁用了本软件，不擅自重新开启。
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static bool Reconcile(bool enabled, out string? error)
    {
        error = null;
        if (!IsSupported) return true;

        try
        {
            var command = BuildCommand();

            if (!enabled)
                return TrySet(false, out error);

            var current = ReadRunCommand();
            if (string.IsNullOrWhiteSpace(current))
            {
                // 首次运行（默认开启）或启动项被删除：重新写入。
                return TrySet(true, out error);
            }

            if (IsApprovalDisabled())
            {
                // 用户在 Windows“设置 → 应用 → 启动”里关闭了本软件。
                // 只更新可执行文件路径，保留“禁用”状态，避免开机时偷偷重新启用。
                if (!string.Equals(current, command, StringComparison.Ordinal))
                    WriteRunCommand(command);
                return true;
            }

            if (!string.Equals(current, command, StringComparison.Ordinal))
                return TrySet(true, out error);

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>真正写入或删除当前用户的 Run 启动项，并读回校验。</summary>
    [SupportedOSPlatform("windows")]
    public static bool TrySet(bool enabled, out string? error)
    {
        error = null;
        if (!IsSupported) return true;

        try
        {
            var command = BuildCommand();

            using (var runKey = Registry.CurrentUser.CreateSubKey(RunKeyPath))
            {
                if (runKey is null)
                {
                    error = "无法打开当前用户的启动项注册表";
                    return false;
                }

                if (enabled)
                    runKey.SetValue(ValueName, command, RegistryValueKind.String);
                else
                    runKey.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            // Windows 的“启动应用”开关把禁用状态放在 StartupApproved；
            // 只删 Run 值不够，必须同时清掉它，否则重新开启时仍可能被系统挡住。
            using (var approved = Registry.CurrentUser.OpenSubKey(ApprovedKeyPath, writable: true))
            {
                approved?.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            var actual = ReadRunCommand();
            if (enabled)
            {
                if (!string.Equals(actual, command, StringComparison.Ordinal))
                {
                    error = "启动项写入后校验失败";
                    return false;
                }

                if (IsApprovalDisabled())
                {
                    error = "启动项仍被 Windows 标记为禁用";
                    return false;
                }
            }
            else if (!string.IsNullOrWhiteSpace(actual))
            {
                error = "启动项删除后仍然存在";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static string BuildCommand()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
            exe = Path.Combine(AppContext.BaseDirectory, "ShotMerge.App.exe");

        // 开发/框架依赖模式可能是 dotnet.exe ShotMerge.App.dll；
        // 正式发布是自包含单文件，ProcessPath 就是 ShotMerge.App.exe。
        var fileName = Path.GetFileNameWithoutExtension(exe);
        if (string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var entry = Assembly.GetEntryAssembly()?.Location;
            if (!string.IsNullOrWhiteSpace(entry) &&
                entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                return $"\"{exe}\" \"{entry}\"";
            }
        }

        return $"\"{exe}\"";
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadRunCommand()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(ValueName) as string;
    }

    [SupportedOSPlatform("windows")]
    private static void WriteRunCommand(string command)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
        key?.SetValue(ValueName, command, RegistryValueKind.String);
    }

    [SupportedOSPlatform("windows")]
    private static bool IsApprovalDisabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(ApprovedKeyPath);
        if (key?.GetValue(ValueName) is not byte[] data || data.Length == 0)
            return false;

        // 常见值：0x02/0x06 = 启用，0x03/0x07 = 禁用。
        // 用最低位判断，兼容 Windows 后续写入的其他偶数/奇数状态。
        return (data[0] & 1) == 1;
    }
}
