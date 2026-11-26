namespace ShotMerge.Server;

/// <summary>
/// 运行配置与路径。绿色版原则：软件自己的数据全部放在安装根目录，不写系统盘。
///
/// 路径优先级：
///   SHOTMERGE_DATA_ROOT 环境变量
///   > 开发模式（仓库根目录）
///   > 便携模式（可执行文件所在目录）
///
/// 配置/缓存：&lt;DataRoot&gt;/config
/// 默认数据目录：开发模式使用内部目录，便携模式使用 data。
/// </summary>
public static class AppConfig
{
    /// <summary>软件数据根目录（绿色版为可执行文件所在目录）。</summary>
    public static string DataRoot { get; } = FindDataRoot();

    public static bool IsDevelopment { get; } = DetectDevelopment();

    private static AppSettings? _settings;
    public static AppSettings Settings => _settings ??= SettingsStore.Load();

    public static void ReloadSettings() => _settings = SettingsStore.Load();

    /// <summary>默认数据目录：开发用 .sandbox，分发版用 data。</summary>
    public static string SandboxRoot =>
        Path.Combine(DataRoot, IsDevelopment ? ".sandbox" : "data");

    public static string ScreenshotRoot =>
        ResolvePath(Env("SHOTMERGE_SCREENSHOT_ROOT"))
        ?? ResolvePath(Settings.ScreenshotRoot)
        ?? Path.Combine(SandboxRoot, "screenshots");

    public static string WorkRoot =>
        ResolvePath(Env("SHOTMERGE_WORK_ROOT"))
        ?? ResolvePath(Settings.WorkRoot)
        ?? Path.Combine(SandboxRoot, "work");

    public static bool AllowExternalRoot =>
        Env("SHOTMERGE_ALLOW_EXTERNAL") == "1" || Settings.AllowExternalRoot;

    public static string ListenAddress =>
        Env("SHOTMERGE_LISTEN") ?? Settings.ListenAddress ?? "127.0.0.1";

    public static int Port =>
        int.TryParse(Env("SHOTMERGE_PORT"), out var p) ? p : Settings.Port ?? 8765;

    public static string Token =>
        Env("SHOTMERGE_TOKEN") ?? Settings.Token ?? "sm2026";

    public static string DeviceName =>
        Env("SHOTMERGE_DEVICE_NAME") ?? Settings.DeviceName ?? Environment.MachineName;

    public static string GameNameLanguage =>
        Env("SHOTMERGE_GAME_LANG") ?? Settings.GameNameLanguage ?? "schinese";

    public static bool AutoOrganize => Settings.AutoOrganize ?? true;

    public static bool TutorialShown => Settings.TutorialShown ?? false;

    public static int MaxParallelUploads =>
        int.TryParse(Env("SHOTMERGE_MAX_PARALLEL"), out var n) ? n : 2;

    private static string? Env(string key)
    {
        var v = Environment.GetEnvironmentVariable(key);
        return string.IsNullOrWhiteSpace(v) ? null : v;
    }

    private static string? ResolvePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return Path.IsPathRooted(value)
            ? Path.GetFullPath(value)
            : Path.GetFullPath(Path.Combine(DataRoot, value));
    }

    private static string FindDataRoot()
    {
        var env = Environment.GetEnvironmentVariable("SHOTMERGE_DATA_ROOT");
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(env);

        // 便携/绿色版：数据放在可执行文件旁边。
        // 开发模式由 scripts/env.sh 设置 SHOTMERGE_DATA_ROOT 指向仓库根目录。
        return Path.GetFullPath(AppContext.BaseDirectory);
    }

    private static bool DetectDevelopment()
    {
        return Directory.Exists(Path.Combine(DataRoot, "primary-dotnet")) &&
               Directory.Exists(Path.Combine(DataRoot, "secondary-decky"));
    }
}
