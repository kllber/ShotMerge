using System.Text.Json;

namespace ShotMerge.Core;

public sealed class ExclusionRecord
{
    public string Name { get; set; } = "";
    public long AppId { get; set; }
    public DateTime ExcludedAtUtc { get; set; }
}

/// <summary>
/// 主机/次要机共享的“永不上传”名单。按原始文件名匹配，文件改名不生效；
/// 这是用户主动删除照片后的持久化排除指令。
/// </summary>
public sealed class ExclusionStore
{
    private readonly string _path;
    private readonly Dictionary<string, ExclusionRecord> _map =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    // UI 写排除记录、接收服务读排除记录可能同时发生；同进程内串行化文件读写，
    // 避免 Windows 上 File.Move 撞上 File.ReadAllText 的共享锁而丢记录。
    private static readonly object FileGate = new();

    private ExclusionStore(string path) => _path = path;

    public static string PathFor(string workRoot) =>
        Path.Combine(workRoot, "exclusions.json");

    public static ExclusionStore Load(string workRoot)
    {
        var store = new ExclusionStore(PathFor(workRoot));
        lock (FileGate)
        {
            try
            {
                var path = store._path;
                if (!File.Exists(path)) return store;

                // 允许其他线程/进程在读取期间替换文件；读到的仍是完整旧版本或新版本。
                using var stream = new FileStream(
                    path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                var rows = JsonSerializer.Deserialize<List<ExclusionRecord>>(
                    reader.ReadToEnd());
                if (rows is null) return store;
                lock (store._lock)
                {
                    foreach (var row in rows)
                    {
                        if (!string.IsNullOrWhiteSpace(row.Name))
                            store._map[row.Name] = row;
                    }
                }
            }
            catch { /* 坏文件忽略；后续重新写 */ }
        }
        return store;
    }

    public bool IsExcluded(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        lock (_lock) return _map.ContainsKey(Path.GetFileName(name));
    }

    public IReadOnlyList<ExclusionRecord> Snapshot()
    {
        lock (_lock)
            return _map.Values.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public void Add(string name, long appId)
    {
        name = Path.GetFileName(name);
        if (string.IsNullOrWhiteSpace(name)) return;
        lock (_lock)
        {
            _map[name] = new ExclusionRecord
            {
                Name = name,
                AppId = appId,
                ExcludedAtUtc = DateTime.UtcNow,
            };
        }
    }

    public void Save()
    {
        List<ExclusionRecord> rows;
        lock (_lock) rows = _map.Values.ToList();

        lock (FileGate)
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var temp = _path + ".tmp";
            File.WriteAllText(
                temp,
                JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));

            // 杀毒软件/OneDrive 可能短暂占用目标文件；重试几次再报失败。
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, _path, overwrite: true);
                    return;
                }
                catch (IOException) when (attempt < 3)
                {
                    Thread.Sleep(40);
                }
            }
        }
    }
}
