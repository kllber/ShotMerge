using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace ShotMerge.App;

/// <summary>
/// Windows 首次启动时创建桌面快捷方式。只在发布版第一次运行时调用一次，
/// 用单独的 ShotMerge.ico 作为快捷方式图标，避免 exe 图标缓存把旧图标带回来。
/// </summary>
internal static class DesktopShortcutService
{
    public const string ShortcutName = "ShotMerge";

    [SupportedOSPlatform("windows")]
    public static bool TryCreateOrRepair(string exePath, string iconPath, out string? error)
    {
        error = null;
        if (!OperatingSystem.IsWindows())
        {
            error = "仅 Windows 支持创建桌面快捷方式";
            return false;
        }

        object? shell = null;
        object? shortcut = null;
        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop))
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                desktop = Path.Combine(home, "Desktop");
            }
            if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop))
            {
                error = "找不到桌面目录";
                return false;
            }

            var shortcutPath = Path.Combine(desktop, ShortcutName + ".lnk");
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
            {
                error = "系统没有 WScript.Shell，无法创建快捷方式";
                return false;
            }

            shell = Activator.CreateInstance(shellType);
            if (shell is null)
            {
                error = "无法创建 WScript.Shell";
                return false;
            }

            shortcut = shellType.InvokeMember(
                "CreateShortcut",
                BindingFlags.InvokeMethod,
                binder: null,
                target: shell,
                args: new object[] { shortcutPath });
            if (shortcut is null)
            {
                error = "无法创建快捷方式对象";
                return false;
            }

            var shortcutType = shortcut.GetType();
            Set(shortcutType, shortcut, "TargetPath", exePath);
            Set(shortcutType, shortcut, "WorkingDirectory", Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory);
            Set(shortcutType, shortcut, "Description", "ShotMerge - Steam 截图同步与整理");
            if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
                Set(shortcutType, shortcut, "IconLocation", iconPath + ",0");

            shortcutType.InvokeMember(
                "Save",
                BindingFlags.InvokeMethod,
                binder: null,
                target: shortcut,
                args: null);

            if (!File.Exists(shortcutPath))
            {
                error = "快捷方式保存后没有找到文件";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            Release(shortcut);
            Release(shell);
        }
    }

    private static void Set(Type type, object target, string name, string value)
    {
        type.InvokeMember(
            name,
            BindingFlags.SetProperty,
            binder: null,
            target: target,
            args: new object[] { value });
    }

    [SupportedOSPlatform("windows")]
    private static void Release(object? value)
    {
        if (value is null) return;
        try
        {
            if (Marshal.IsComObject(value))
                Marshal.FinalReleaseComObject(value);
        }
        catch { }
    }
}
