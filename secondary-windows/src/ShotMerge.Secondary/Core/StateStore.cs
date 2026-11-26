using System.Text.Json;

namespace ShotMerge.Secondary;

public sealed class FileRecord
{
    public string Path { get; set; } = "";
    public string? FileId { get; set; }
    public long AppId { get; set; }
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public DateTime MtimeUtc { get; set; }
    public string Status { get; set; } = "pending";
    public long Offset { get; set; }
    public int RetryCount { get; set; }
    public string LastError { get; set; } = "";
    public string AppName { get; set; } = "";
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class StateFile
{
    public Dictionary<string, FileRecord> Files { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// 次端状态库。使用独立 JSON 文件 + 原子替换，避免引入主端的 SQLite/服务依赖。
/// 状态语义与 Decky 次端一致：pending/uploading/uploaded/conflict/failed/
/// gone/deleted/host_missing/invalid/excluded。
/// </summary>
public sealed class StateStore : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, FileRecord> _files =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly string _path;
    private Task? _saveTask;
    private bool _dirty;
    private bool _disposed;

    public StateStore(string path)
    {
        _path = path;
        Load();
    }

    public FileRecord? Get(string path)
    {
        lock (_gate)
            return _files.TryGetValue(path, out var record) ? Clone(record) : null;
    }

    public FileRecord UpsertSeen(
        string path,
        long appId,
        string name,
        long size,
        DateTime mtimeUtc,
        string appName = "")
    {
        lock (_gate)
        {
            if (!_files.TryGetValue(path, out var record))
            {
                record = new FileRecord
                {
                    Path = path,
                    AppId = appId,
                    Name = name,
                    Size = size,
                    MtimeUtc = mtimeUtc,
                    Status = "pending",
                    AppName = appName,
                    UpdatedUtc = DateTime.UtcNow,
                };
                _files[path] = record;
            }
            else
            {
                var changed = record.AppId != appId ||
                              !string.Equals(record.Name, name, StringComparison.Ordinal) ||
                              record.Size != size ||
                              Math.Abs((record.MtimeUtc - mtimeUtc).TotalSeconds) > 0.001;

                if (changed)
                {
                    // 文件被替换/改写：旧哈希、旧 offset、旧状态都失效。
                    record.FileId = null;
                    record.AppId = appId;
                    record.Name = name;
                    record.Size = size;
                    record.MtimeUtc = mtimeUtc;
                    record.Status = "pending";
                    record.Offset = 0;
                    record.RetryCount = 0;
                    record.LastError = "";
                    record.AppName = appName;
                    record.UpdatedUtc = DateTime.UtcNow;
                }
                else if (record.Status is "gone" or "deleted")
                {
                    record.Status = "pending";
                    record.Offset = 0;
                    record.RetryCount = 0;
                    record.LastError = "";
                    record.UpdatedUtc = DateTime.UtcNow;
                }
                else if (!string.IsNullOrWhiteSpace(appName) &&
                         !string.Equals(record.AppName, appName, StringComparison.Ordinal))
                {
                    record.AppName = appName;
                    record.UpdatedUtc = DateTime.UtcNow;
                }
            }

            SaveSoonLocked();
            return Clone(record);
        }
    }

    public void SetHash(string path, string fileId)
    {
        lock (_gate)
        {
            if (!_files.TryGetValue(path, out var record) || record.FileId == fileId) return;
            record.FileId = fileId;
            record.UpdatedUtc = DateTime.UtcNow;
            SaveSoonLocked();
        }
    }

    public void SetOffset(string path, long offset)
    {
        lock (_gate)
        {
            if (!_files.TryGetValue(path, out var record)) return;
            record.Offset = Math.Max(0, offset);
            record.UpdatedUtc = DateTime.UtcNow;
            SaveSoonLocked();
        }
    }

    public void Mark(string path, string status, string error = "", int? retry = null)
    {
        lock (_gate)
        {
            if (!_files.TryGetValue(path, out var record)) return;
            record.Status = status;
            record.LastError = error;
            if (retry.HasValue) record.RetryCount = retry.Value;
            record.UpdatedUtc = DateTime.UtcNow;
            SaveSoonLocked();
        }
    }

    public void MarkUploaded(string path)
    {
        lock (_gate)
        {
            if (!_files.TryGetValue(path, out var record)) return;
            record.Status = "uploaded";
            record.Offset = record.Size;
            record.LastError = "";
            record.RetryCount = 0;
            record.UpdatedUtc = DateTime.UtcNow;
            SaveSoonLocked();
        }
    }

    public void MarkHostMissing(string path) => Mark(path, "host_missing", "主机已删除该文件", 0);
    public void MarkExcluded(string path) => Mark(path, "excluded", "主机器要求永不上传", 0);
    public void MarkInvalid(string path, string error) => Mark(path, "invalid", error, 0);
    public void MarkConflict(string path, string error) => Mark(path, "conflict", error);
    public void MarkFailed(string path, string error, int retry) => Mark(path, "failed", error, retry);
    public void MarkGone(string path) => Mark(path, "gone", "源文件不存在", 0);
    public void MarkDeleted(string path) => Mark(path, "deleted", "本地副本已删除", 0);

    public void MarkPending(string path)
    {
        lock (_gate)
        {
            if (!_files.TryGetValue(path, out var record)) return;
            record.Status = "pending";
            record.Offset = 0;
            record.RetryCount = 0;
            record.LastError = "";
            record.UpdatedUtc = DateTime.UtcNow;
            SaveSoonLocked();
        }
    }

    public void ResetInflight()
    {
        lock (_gate)
        {
            foreach (var record in _files.Values.Where(x => x.Status == "uploading"))
            {
                record.Status = "pending";
                record.Offset = 0;
                record.UpdatedUtc = DateTime.UtcNow;
            }
            SaveSoonLocked();
        }
    }

    public List<FileRecord> Pending(int? limit = null, long? appId = null)
    {
        lock (_gate)
        {
            var query = _files.Values.Where(x =>
                x.Status is "pending" or "failed" or "uploading");
            if (appId.HasValue) query = query.Where(x => x.AppId == appId.Value);
            IEnumerable<FileRecord> ordered = query
                .OrderBy(x => x.AppId)
                .ThenBy(x => x.UpdatedUtc);
            if (limit.HasValue) ordered = ordered.Take(Math.Max(1, limit.Value));
            return ordered.Select(Clone).ToList();
        }
    }

    public List<FileRecord> Uploaded()
    {
        lock (_gate)
            return _files.Values.Where(x => x.Status == "uploaded" && x.FileId is not null)
                .OrderBy(x => x.AppId).ThenBy(x => x.Name).Select(Clone).ToList();
    }

    public List<FileRecord> HostMissing()
    {
        lock (_gate)
            return _files.Values.Where(x => x.Status == "host_missing")
                .OrderBy(x => x.AppId).ThenBy(x => x.Name).Select(Clone).ToList();
    }

    public List<FileRecord> Invalid()
    {
        lock (_gate)
            return _files.Values.Where(x => x.Status == "invalid")
                .OrderBy(x => x.AppId).ThenBy(x => x.Name).Select(Clone).ToList();
    }

    /// <summary>同步页“最近记录”：按最后更新时间倒序，包含已上传/失败/待传等。</summary>
    public List<FileRecord> Recent(int limit = 100)
    {
        lock (_gate)
        {
            return _files.Values
                .OrderByDescending(x => x.UpdatedUtc)
                .Take(Math.Max(1, limit))
                .Select(Clone)
                .ToList();
        }
    }

    public Dictionary<string, int> Counts()
    {
        lock (_gate)
        {
            return _files.Values
                .GroupBy(x => x.Status, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        }
    }

    public void SaveNow()
    {
        lock (_gate)
        {
            _dirty = false;
            SaveCoreLocked();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _dirty = false;
            SaveCoreLocked();
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var json = File.ReadAllText(_path);
            var state = JsonSerializer.Deserialize<StateFile>(json, JsonOptions);
            if (state?.Files is null) return;
            foreach (var pair in state.Files)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null) continue;
                if (pair.Value.Status == "uploading") pair.Value.Status = "pending";
                _files[pair.Key] = pair.Value;
            }
        }
        catch (Exception ex)
        {
            SecondaryLog.Warn("读取次端状态失败，使用空状态：" + ex.Message);
            _files.Clear();
        }
    }

    private void SaveSoonLocked()
    {
        if (_disposed) return;
        _dirty = true;
        if (_saveTask is { IsCompleted: false }) return;
        _saveTask = Task.Run(DelayedSaveAsync);
    }

    private async Task DelayedSaveAsync()
    {
        try
        {
            await Task.Delay(600).ConfigureAwait(false);
            lock (_gate)
            {
                if (_disposed || !_dirty)
                {
                    _saveTask = null;
                    return;
                }
                _dirty = false;
                SaveCoreLocked();
                _saveTask = null;
            }
        }
        catch (Exception ex)
        {
            SecondaryLog.Warn("保存次端状态失败：" + ex.Message);
            lock (_gate) _saveTask = null;
        }
    }

    private void SaveCoreLocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var state = new StateFile
            {
                Files = _files.ToDictionary(
                    pair => pair.Key,
                    pair => Clone(pair.Value),
                    StringComparer.OrdinalIgnoreCase),
            };
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(state, JsonOptions));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            SecondaryLog.Warn("保存次端状态文件失败：" + ex.Message);
        }
    }

    private static FileRecord Clone(FileRecord record) => new()
    {
        Path = record.Path,
        FileId = record.FileId,
        AppId = record.AppId,
        Name = record.Name,
        Size = record.Size,
        MtimeUtc = record.MtimeUtc,
        Status = record.Status,
        Offset = record.Offset,
        RetryCount = record.RetryCount,
        LastError = record.LastError,
        AppName = record.AppName,
        UpdatedUtc = record.UpdatedUtc,
    };
}
