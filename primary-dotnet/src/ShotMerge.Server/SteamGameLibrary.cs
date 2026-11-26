using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ShotMerge.Server;

public sealed record SteamInstalledGame(
    long AppId,
    string Name,
    string InstallDir,
    string Folder);

/// <summary>
/// 只读 Steam 本地安装清单：libraryfolders.vdf + appmanifest_*.acf。
///
/// 用途：
/// - 把 steamapps\common 下运行的进程映射回具体 AppID（判断“当前这款游戏”是否在运行）；
/// - 网络查名失败时，用 appmanifest 的 name 作为游戏名兜底。
///
/// 安全边界：只读 Steam 自己的清单文件与进程可执行文件路径；
/// 不扫描截图目录、不读游戏文件、不注入、不读游戏内存。
/// </summary>
public static class SteamGameLibrary
{
    private static readonly object IndexLock = new();
    private static readonly object RunningLock = new();

    private static Dictionary<long, SteamInstalledGame> _games = new();
    private static string? _steamRoot;
    private static DateTime _lastIndexScanUtc = DateTime.MinValue;
    private static bool _indexScanned;

    private static List<SteamInstalledGame>? _runningCache;
    private static DateTime _lastRunningScanUtc = DateTime.MinValue;
    private static bool _lastRunningScanOk;
    private static string? _lastLoggedRoot;
    private static int _lastLoggedCount = -1;

    private static readonly TimeSpan IndexTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RunningTtl = TimeSpan.FromSeconds(3);

    // Steam 工具/运行库，不是游戏；用于侧边栏展示时过滤。
    private static readonly HashSet<long> NonGameAppIds = new()
    {
        228980,  // Steamworks Common Redistributables
        250820,  // SteamVR
        431960,  // Wallpaper Engine
        1070560, // Steam Linux Runtime
        1391110, // Steam Linux Runtime - Soldier
        1628350, // Steam Linux Runtime - Sniper
        1493710, // Proton Experimental
    };

    private static string? TestRoot
    {
        get
        {
            var path = Environment.GetEnvironmentVariable("SHOTMERGE_TEST_STEAM_ROOT");
            return !string.IsNullOrWhiteSpace(path) && Directory.Exists(path)
                ? Path.GetFullPath(path)
                : null;
        }
    }

    private static bool CanReadLocal => OperatingSystem.IsWindows() || TestRoot is not null;

    public static IReadOnlyList<SteamInstalledGame> GetRunningGames()
    {
        // 测试根目录只用于离线验证 appmanifest 解析/名字兜底；进程检测仍只在 Windows 做。
        if (!OperatingSystem.IsWindows()) return Array.Empty<SteamInstalledGame>();

        var games = EnsureIndex();
        if (games.Count == 0) return Array.Empty<SteamInstalledGame>();

        lock (RunningLock)
        {
            if (_runningCache is not null &&
                DateTime.UtcNow - _lastRunningScanUtc < RunningTtl)
            {
                return _runningCache.ToList();
            }

            _lastRunningScanUtc = DateTime.UtcNow;
            _lastRunningScanOk = false;

            var running = new Dictionary<long, SteamInstalledGame>();
            try
            {
                foreach (var process in Process.GetProcesses())
                {
                    try
                    {
                        var path = process.MainModule?.FileName;
                        if (string.IsNullOrWhiteSpace(path)) continue;

                        foreach (var game in games.Values)
                        {
                            if (!path!.StartsWith(
                                    game.Folder + Path.DirectorySeparatorChar,
                                    StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            if (!NonGameAppIds.Contains(game.AppId))
                                running[game.AppId] = game;
                            break;
                        }
                    }
                    catch
                    {
                        // 受保护/权限不足的进程直接跳过
                    }
                    finally
                    {
                        process.Dispose();
                    }
                }

                _lastRunningScanOk = true;
            }
            catch
            {
                _lastRunningScanOk = false;
            }

            _runningCache = running.Values
                .OrderBy(g => g.Name, StringComparer.CurrentCulture)
                .ToList();
            return _runningCache.ToList();
        }
    }

    /// <summary>
    /// 只判断指定 AppID 是否在运行。
    /// null = 无法判断（没有 Steam/本地库或进程枚举失败）；false = 本地未安装或没在跑。
    /// </summary>
    public static bool? IsAppRunning(long appId)
    {
        // 测试钩子：只用于 Headless 验证“只等待当前游戏”的逻辑，不参与正常生产。
        var simulated = Environment.GetEnvironmentVariable("SHOTMERGE_TEST_GAME_RUNNING");
        if (long.TryParse(simulated, out var simulatedAppId))
            return simulatedAppId == appId;

        if (!OperatingSystem.IsWindows()) return null;

        var games = EnsureIndex();
        if (games.Count == 0) return null;
        if (!games.ContainsKey(appId)) return false;

        var running = GetRunningGames();
        lock (RunningLock)
        {
            if (!_lastRunningScanOk) return null;
            return running.Any(g => g.AppId == appId);
        }
    }

    /// <summary>只读 appmanifest 里的 name；找不到返回 null。不联网。</summary>
    public static string? TryGetGameName(long appId)
    {
        if (!CanReadLocal) return null;

        var games = EnsureIndex();
        return games.TryGetValue(appId, out var game) &&
               !string.IsNullOrWhiteSpace(game.Name)
            ? game.Name
            : null;
    }

    public static string? SteamRoot
    {
        get
        {
            if (!CanReadLocal) return null;
            EnsureIndex();
            return _steamRoot;
        }
    }

    /// <summary>Steam 安装/卸载后强制重新扫描（当前没有 UI 调用，留给未来）。</summary>
    public static void Invalidate()
    {
        lock (IndexLock)
        {
            _indexScanned = false;
            _lastIndexScanUtc = DateTime.MinValue;
            _games = new();
        }

        lock (RunningLock)
        {
            _runningCache = null;
            _lastRunningScanUtc = DateTime.MinValue;
            _lastRunningScanOk = false;
        }
    }

    private static Dictionary<long, SteamInstalledGame> EnsureIndex()
    {
        lock (IndexLock)
        {
            if (_indexScanned && DateTime.UtcNow - _lastIndexScanUtc < IndexTtl)
                return new Dictionary<long, SteamInstalledGame>(_games);

            _indexScanned = true;
            _lastIndexScanUtc = DateTime.UtcNow;

            try { ScanIndex(); }
            catch { _games = new(); }

            return new Dictionary<long, SteamInstalledGame>(_games);
        }
    }

    private static void ScanIndex()
    {
        var root = FindSteamRoot();
        if (root is null)
        {
            _steamRoot = null;
            _games = new();
            return;
        }

        _steamRoot = root;

        var libraries = new List<string> { root };
        try
        {
            var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdf))
            {
                foreach (Match m in Regex.Matches(
                             File.ReadAllText(vdf),
                             "\"path\"\\s+\"([^\"]+)\"",
                             RegexOptions.IgnoreCase))
                {
                    var path = Unescape(m.Groups[1].Value);
                    if (!string.IsNullOrWhiteSpace(path))
                        libraries.Add(path);
                }
            }
        }
        catch { }

        var games = new Dictionary<long, SteamInstalledGame>();

        foreach (var library in libraries.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var steamapps = Path.Combine(library, "steamapps");
            if (!Directory.Exists(steamapps)) continue;

            IEnumerable<string> manifests;
            try { manifests = Directory.EnumerateFiles(steamapps, "appmanifest_*.acf"); }
            catch { continue; }

            foreach (var acf in manifests)
            {
                try
                {
                    var text = File.ReadAllText(acf);
                    var appIdText = AcfValue(text, "appid");
                    var name = AcfValue(text, "name");
                    var installDir = AcfValue(text, "installdir");

                    if (!long.TryParse(appIdText, out var appId) || appId <= 0) continue;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (string.IsNullOrWhiteSpace(installDir)) continue;

                    var folder = Path.Combine(steamapps, "common", installDir);
                    if (!Directory.Exists(folder)) continue;

                    games[appId] = new SteamInstalledGame(appId, name, installDir, folder);
                }
                catch
                {
                    // 单个 manifest 损坏不影响其他游戏
                }
            }
        }

        _games = games;

        if (!string.Equals(_lastLoggedRoot, root, StringComparison.OrdinalIgnoreCase) ||
            _lastLoggedCount != games.Count)
        {
            _lastLoggedRoot = root;
            _lastLoggedCount = games.Count;
            AppLog.Info($"Steam 本地清单：{games.Count} 个已安装游戏，root={root}");
        }
    }

    private static string? FindSteamRoot()
    {
        if (TestRoot is { } testRoot) return Normalize(testRoot);
        if (!OperatingSystem.IsWindows()) return null;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (key?.GetValue("SteamPath") is string path && Directory.Exists(path))
                return Normalize(path);
        }
        catch { }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\WOW6432Node\Valve\Steam");
            if (key?.GetValue("InstallPath") is string path && Directory.Exists(path))
                return Normalize(path);
        }
        catch { }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Valve\Steam");
            if (key?.GetValue("InstallPath") is string path && Directory.Exists(path))
                return Normalize(path);
        }
        catch { }

        foreach (var path in new[]
                 {
                     Path.Combine(
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                         "Steam"),
                     Path.Combine(
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         "Steam"),
                 })
        {
            if (Directory.Exists(path)) return Normalize(path);
        }

        return null;
    }

    private static string Normalize(string path) =>
        Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static string AcfValue(string text, string key)
    {
        var m = Regex.Match(
            text,
            $"\"{Regex.Escape(key)}\"\\s+\"([^\"]*)\"",
            RegexOptions.IgnoreCase);

        return m.Success ? Unescape(m.Groups[1].Value) : "";
    }

    private static string Unescape(string value) =>
        value.Replace("\\\\", "\\").Replace("\\\"", "\"");
}
