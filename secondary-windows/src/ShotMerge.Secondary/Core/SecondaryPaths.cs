namespace ShotMerge.Secondary;

/// <summary>
/// Windows 次要机的独立数据根目录。
///
/// 次端绝不使用主端的 config/data；便携版默认放在 exe 同目录，
/// 测试或多实例时可用 SHOTMERGE_SECONDARY_DATA_ROOT 指向独立目录。
/// </summary>
public static class SecondaryPaths
{
    public static string DataRoot { get; } = ResolveDataRoot();

    public static string ConfigDir => Path.Combine(DataRoot, "config");
    public static string ConfigPath => Path.Combine(ConfigDir, "secondary.json");
    public static string DataDir => Path.Combine(DataRoot, "data");
    public static string StatePath => Path.Combine(DataDir, "secondary-state.json");
    public static string LockPath => Path.Combine(DataDir, "secondary.lock");
    public static string LogPath => Path.Combine(DataRoot, "logs", "secondary.log");

    public static void Ensure()
    {
        Directory.CreateDirectory(ConfigDir);
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
    }

    private static string ResolveDataRoot()
    {
        var env = Environment.GetEnvironmentVariable("SHOTMERGE_SECONDARY_DATA_ROOT");
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(env);
        return Path.GetFullPath(AppContext.BaseDirectory);
    }
}
