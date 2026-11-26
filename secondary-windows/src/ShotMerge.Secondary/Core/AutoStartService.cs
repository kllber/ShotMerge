using System.Reflection;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace ShotMerge.Secondary;

/// <summary>
/// Windows 次端的当前用户开机自启动。
/// 使用独立的值名 ShotMergeSecondary，不能覆盖主端的 ShotMerge。
/// </summary>
public static class AutoStartService
{
    private const string RunKeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "ShotMergeSecondary";

    [SupportedOSPlatformGuard("windows")]
    public static bool IsSupported => OperatingSystem.IsWindows();

    /// <summary>开发时用 dotnet 运行不注册，避免把 bin 目录写进开机启动。</summary>
    [SupportedOSPlatformGuard("windows")]
    public static bool CanRegister =>
        IsSupported &&
        !string.Equals(
            Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? ""),
            "dotnet",
            StringComparison.OrdinalIgnoreCase);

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

    /// <summary>启动时同步；用户通过 Windows 设置手动禁用时不要强行恢复。</summary>
    [SupportedOSPlatform("windows")]
    public static bool Reconcile(bool enabled, out string? error)
    {
        error = null;
        if (!IsSupported) return true;

        try
        {
            var command = BuildCommand();
            if (!enabled) return TrySet(false, out error);

            var current = ReadRunCommand();
            if (string.IsNullOrWhiteSpace(current)) return TrySet(true, out error);

            if (IsApprovalDisabled())
            {
                // 保留 Windows“启动应用”里的禁用状态，只更新 exe 路径。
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
                    error = "无法打开当前用户启动项注册表";
                    return false;
                }

                if (enabled)
                    runKey.SetValue(ValueName, command, RegistryValueKind.String);
                else
                    runKey.DeleteValue(ValueName, throwOnMissingValue: false);
            }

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
            exe = Path.Combine(AppContext.BaseDirectory, "ShotMerge.Secondary.exe");

        var fileName = Path.GetFileNameWithoutExtension(exe);
        if (string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var entry = Assembly.GetEntryAssembly()?.Location;
            if (!string.IsNullOrWhiteSpace(entry) &&
                entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                return $"\"{exe}\" \"{entry}\"";
        }

        // 只有开机启动路径带 --autostart，手动双击启动时显示主窗口。
        return $"\"{exe}\" --autostart";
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
        return (data[0] & 1) == 1;
    }
}
