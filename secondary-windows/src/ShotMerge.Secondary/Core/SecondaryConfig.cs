using System.Text.Json;

namespace ShotMerge.Secondary;

/// <summary>Windows 次端的本地配置。字段与 Decky 次端保持同一语义。</summary>
public sealed class SecondaryConfig
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 8765;
    public string Token { get; set; } = "";
    public string DeviceName { get; set; } = DefaultDeviceName();
    public string ScreenshotRoot { get; set; } = "";
    public bool AutoUpload { get; set; } = true;
    public bool Paused { get; set; }
    public int UploadConcurrency { get; set; } = 1;
    public int ChunkSize { get; set; } = 4 * 1024 * 1024;
    public bool ScanOnStart { get; set; } = true;

    // Windows 平台行为。StartWithWindows 默认开启，但只有完成配置后才真正写启动项。
    public bool StartWithWindows { get; set; } = true;
    public bool StartMinimized { get; set; } = true;
    public bool CloseToTray { get; set; } = true;

    // 首次使用提示与配置向导状态。
    public bool FirstRunNoticeShown { get; set; }
    public bool SetupCompleted { get; set; }

    /// <summary>
    /// 只验证“能不能连主机”，不要求已经选好截图目录。
    /// 测试连接、首次配置阶段应使用这个属性。
    /// </summary>
    public bool IsConnectionConfigured =>
        !string.IsNullOrWhiteSpace(Host) &&
        Port is >= 1 and <= 65535 &&
        !string.IsNullOrWhiteSpace(Token);

    public bool IsConfigured =>
        IsConnectionConfigured &&
        !string.IsNullOrWhiteSpace(ScreenshotRoot);

    public static string DefaultDeviceName()
    {
        try
        {
            var machine = Environment.MachineName.Trim();
            return string.IsNullOrWhiteSpace(machine) ? "Windows 次端" : machine + "-Secondary";
        }
        catch
        {
            return "Windows 次端";
        }
    }

    public void Sanitize()
    {
        Host = CleanHost(Host);
        Port = Math.Clamp(Port, 1, 65535);
        Token = (Token ?? "").Trim();
        DeviceName = string.IsNullOrWhiteSpace(DeviceName) ? DefaultDeviceName() : DeviceName.Trim();
        ScreenshotRoot = CleanPath(ScreenshotRoot);
        UploadConcurrency = Math.Clamp(UploadConcurrency, 1, 2);
        ChunkSize = Math.Clamp(ChunkSize, 1024 * 1024, 4 * 1024 * 1024);
    }

    public SecondaryConfig Clone() => (SecondaryConfig)MemberwiseClone();

    private static string CleanHost(string? value)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0) return "";

        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
            !string.IsNullOrWhiteSpace(uri.Host))
            return uri.Host;

        // 允许误填 host:port；端口以单独字段为准。
        if (text.Count(c => c == ':') == 1)
        {
            var parts = text.Split(':', 2);
            if (int.TryParse(parts[1], out _)) return parts[0].Trim();
        }

        return text;
    }

    private static string CleanPath(string? value)
    {
        var text = (value ?? "").Trim().Trim('"');
        if (text.Length == 0) return "";
        try { return Path.GetFullPath(text); }
        catch { return text; }
    }
}

public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private readonly object _gate = new();

    public ConfigStore(string path)
    {
        Path = path;
        Config = Load();
    }

    public string Path { get; }
    public SecondaryConfig Config { get; private set; }

    public SecondaryConfig Reload()
    {
        lock (_gate)
        {
            Config = Load();
            return Config;
        }
    }

    public void Save()
    {
        lock (_gate)
        {
            Config.Sanitize();
            SecondaryPaths.Ensure();
            var temp = Path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(Config, JsonOptions));
            File.Move(temp, Path, overwrite: true);
        }
    }

    public void SetFirstRunNoticeShown()
    {
        lock (_gate)
        {
            Config.FirstRunNoticeShown = true;
            Save();
        }
    }

    private SecondaryConfig Load()
    {
        try
        {
            if (File.Exists(Path))
            {
                var json = File.ReadAllText(Path);
                var config = JsonSerializer.Deserialize<SecondaryConfig>(json, JsonOptions);
                if (config is not null)
                {
                    config.Sanitize();
                    return config;
                }
            }
        }
        catch (Exception ex)
        {
            SecondaryLog.Warn("读取次端配置失败，使用默认配置：" + ex.Message);
        }

        var fresh = new SecondaryConfig();
        fresh.Sanitize();
        return fresh;
    }
}
