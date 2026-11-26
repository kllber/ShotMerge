using System.Text.Json;

namespace ShotMerge.Server;

public sealed class DeviceRecord
{
    public string DeviceName { get; set; } = "";
    public string LastIp { get; set; } = "";
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public int TotalFiles { get; set; }
}

/// <summary>记录连接过本机的次要机器（绿色版数据目录内）。</summary>
public sealed class DeviceRegistry
{
    private const int MaxDevices = 50;

    private readonly string _path;
    private readonly Dictionary<string, DeviceRecord> _map =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private readonly SemaphoreSlim _saveLock = new(1, 1);

    private DeviceRegistry(string path) => _path = path;

    public static DeviceRegistry Load(string workRoot)
    {
        var path = Path.Combine(workRoot, "devices.json");
        var registry = new DeviceRegistry(path);

        try
        {
            if (!File.Exists(path)) return registry;
            var map = JsonSerializer.Deserialize<Dictionary<string, DeviceRecord>>(
                File.ReadAllText(path));
            if (map is null) return registry;

            lock (registry._lock)
            {
                foreach (var kv in map) registry._map[kv.Key] = kv.Value;
                registry.Prune();
            }
        }
        catch { }

        return registry;
    }

    public void Record(string deviceName, string ip, int files)
    {
        deviceName = string.IsNullOrWhiteSpace(deviceName) ? "未知设备" : deviceName.Trim();

        lock (_lock)
        {
            if (!_map.TryGetValue(deviceName, out var record))
            {
                record = new DeviceRecord
                {
                    DeviceName = deviceName,
                    FirstSeenUtc = DateTime.UtcNow,
                };
                _map[deviceName] = record;
            }

            record.LastIp = ip;
            record.LastSeenUtc = DateTime.UtcNow;
            record.TotalFiles += Math.Max(0, files);
            Prune();
        }
    }

    public IReadOnlyList<DeviceRecord> Snapshot()
    {
        lock (_lock)
            return _map.Values.OrderByDescending(d => d.LastSeenUtc).ToList();
    }

    private void Prune()
    {
        var cutoff = DateTime.UtcNow.AddDays(-90);
        foreach (var key in _map
                     .Where(kv => kv.Value.LastSeenUtc < cutoff)
                     .Select(kv => kv.Key)
                     .ToList())
        {
            _map.Remove(key);
        }

        if (_map.Count <= MaxDevices) return;

        foreach (var key in _map
                     .OrderBy(kv => kv.Value.LastSeenUtc)
                     .Take(_map.Count - MaxDevices)
                     .Select(kv => kv.Key)
                     .ToList())
        {
            _map.Remove(key);
        }
    }

    public async Task SaveAsync(CancellationToken ct = default)
    {
        await _saveLock.WaitAsync(ct);
        try
        {
            string json;
            lock (_lock) json = JsonSerializer.Serialize(_map,
                new JsonSerializerOptions { WriteIndented = true });

            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var temp = _path + ".tmp";
            await File.WriteAllTextAsync(temp, json, ct);
            File.Move(temp, _path, overwrite: true);
        }
        catch { }
        finally
        {
            _saveLock.Release();
        }
    }
}
