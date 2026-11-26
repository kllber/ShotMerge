using System.Text.Json;

namespace ShotMerge.Core;

/// <summary>
/// 记录每个归档文件来自哪台设备。
/// 键使用 “AppID/文件名”，这样即使玩家手动改了文件夹名字，来源记录也不会丢。
/// </summary>
public sealed class SourceRegistry
{
    private readonly string _path;
    private readonly string _archiveRoot;
    private readonly Dictionary<string, string> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private readonly SemaphoreSlim _saveLock = new(1, 1);

    private SourceRegistry(string path, string archiveRoot)
    {
        _path = path;
        _archiveRoot = Path.GetFullPath(archiveRoot);
    }

    private string Key(string fullPath)
    {
        var name = Path.GetFileName(fullPath);
        if (ScreenshotName.TryParse(name, out var appId))
            return $"{appId}/{name}";

        return PathUtil.ToRelative(_archiveRoot, fullPath);
    }

    public string? Get(string fullPath)
    {
        var key = Key(fullPath);
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var device)) return device;

            // 兼容旧版本记录
            var absolute = Path.GetFullPath(fullPath);
            if (_map.TryGetValue(absolute, out device)) return device;

            var relative = PathUtil.ToRelative(_archiveRoot, fullPath);
            return _map.TryGetValue(relative, out device) ? device : null;
        }
    }

    public void Set(string fullPath, string device)
    {
        var key = Key(fullPath);
        lock (_lock) _map[key] = device;
    }

    public async Task SaveAsync(CancellationToken ct = default)
    {
        await _saveLock.WaitAsync(ct);
        try
        {
            string json;
            lock (_lock) json = JsonSerializer.Serialize(_map, new JsonSerializerOptions { WriteIndented = true });

            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var temp = _path + ".tmp";
            await File.WriteAllTextAsync(temp, json, ct);
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            _saveLock.Release();
        }
    }

    public static SourceRegistry Load(string workRoot, string archiveRoot)
    {
        var path = Path.Combine(workRoot, "sources.json");
        var registry = new SourceRegistry(path, archiveRoot);
        if (!File.Exists(path)) return registry;

        try
        {
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            if (map is null) return registry;
            lock (registry._lock)
            {
                foreach (var kv in map)
                {
                    string key;
                    if (Path.IsPathRooted(kv.Key))
                    {
                        key = registry.Key(kv.Key);
                    }
                    else
                    {
                        // 旧版本是 “文件夹/文件名”，转成 “AppID/文件名”
                        var name = Path.GetFileName(kv.Key);
                        key = ScreenshotName.TryParse(name, out var appId)
                            ? $"{appId}/{name}"
                            : kv.Key;
                    }
                    registry._map[key] = kv.Value;
                }
            }
        }
        catch { /* 坏文件忽略，重新记录 */ }

        return registry;
    }
}
