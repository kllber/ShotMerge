using System.Text.Json;

namespace ShotMerge.Core;

/// <summary>
/// 哈希索引：fileId(sha256) -> 归档路径。
/// 路径以归档根目录为基准存相对路径，整个软件目录移动后仍有效。
/// </summary>
public sealed class HashIndex
{
    private readonly string _indexPath;
    private readonly string _baseRoot;
    private readonly Dictionary<string, string> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private readonly SemaphoreSlim _saveLock = new(1, 1);

    private HashIndex(string baseRoot, string indexPath)
    {
        _baseRoot = Path.GetFullPath(baseRoot);
        _indexPath = indexPath;
    }

    public int Count
    {
        get { lock (_lock) return _map.Count; }
    }

    public bool Contains(string fileId)
    {
        lock (_lock) return _map.ContainsKey(fileId);
    }

    public void Add(string fileId, string path)
    {
        lock (_lock) _map[fileId] = PathUtil.ToRelative(_baseRoot, path);
    }

    /// <summary>取回绝对路径；索引里的文件不存在时返回的路径也可能已失效，调用方需 File.Exists 校验。</summary>
    public string? GetPath(string fileId)
    {
        lock (_lock)
        {
            return _map.TryGetValue(fileId, out var stored)
                ? PathUtil.Resolve(_baseRoot, stored)
                : null;
        }
    }

    public async Task SaveAsync(CancellationToken ct = default)
    {
        await _saveLock.WaitAsync(ct);
        try
        {
            string json;
            lock (_lock) json = JsonSerializer.Serialize(_map);

            var dir = Path.GetDirectoryName(_indexPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var temp = _indexPath + ".tmp";
            await File.WriteAllTextAsync(temp, json, ct);
            File.Move(temp, _indexPath, overwrite: true);
        }
        finally
        {
            _saveLock.Release();
        }
    }

    /// <summary>只加载已有索引；不存在则返回空索引（不扫描、不读文件，避免启动卡顿）。</summary>
    public static async Task<HashIndex> LoadAsync(
        string archiveRoot,
        string indexPath,
        CancellationToken ct = default)
    {
        var index = new HashIndex(archiveRoot, indexPath);
        var dir = Path.GetDirectoryName(indexPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        if (!File.Exists(indexPath)) return index;

        var json = await File.ReadAllTextAsync(indexPath, ct);
        var map = JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new();
        lock (index._lock)
        {
            foreach (var kv in map)
            {
                index._map[kv.Key] = Path.IsPathRooted(kv.Value)
                    ? PathUtil.ToRelative(archiveRoot, kv.Value)
                    : kv.Value;
            }
        }

        return index;
    }

    /// <summary>强制扫描归档目录重建索引；仅用于索引丢失/为空/损坏。</summary>
    public static async Task<HashIndex> RebuildAsync(
        string archiveRoot,
        string indexPath,
        CancellationToken ct = default)
    {
        var index = new HashIndex(archiveRoot, indexPath);
        var dir = Path.GetDirectoryName(indexPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        if (Directory.Exists(archiveRoot))
        {
            foreach (var file in Directory.EnumerateFiles(archiveRoot, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var hash = await Hashing.Sha256FileAsync(file, ct);
                    index.Add(hash, file);
                }
                catch { /* 单文件失败不影响整体 */ }
            }
        }

        await index.SaveAsync(ct);
        return index;
    }

    /// <summary>索引存在则加载；不存在则扫描归档目录重建。</summary>
    public static async Task<HashIndex> LoadOrRebuildAsync(
        string archiveRoot,
        string indexPath,
        CancellationToken ct = default)
    {
        if (File.Exists(indexPath))
            return await LoadAsync(archiveRoot, indexPath, ct);

        var index = new HashIndex(archiveRoot, indexPath);
        var dir = Path.GetDirectoryName(indexPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        if (Directory.Exists(archiveRoot))
        {
            foreach (var file in Directory.EnumerateFiles(archiveRoot, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var hash = await Hashing.Sha256FileAsync(file, ct);
                    index.Add(hash, file);
                }
                catch { /* 单文件失败不影响整体 */ }
            }
        }

        await index.SaveAsync(ct);
        return index;
    }
}
