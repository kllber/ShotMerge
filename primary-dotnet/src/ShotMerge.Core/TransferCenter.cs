namespace ShotMerge.Core;

public enum TransferKind
{
    Upload,
    Organize,
}

public enum TransferState
{
    Waiting,
    Running,
    Completed,
    Failed,
}

public sealed class TransferRecord
{
    public string Id { get; init; } = "";
    public TransferKind Kind { get; init; }
    public string Device { get; init; } = "";
    public string Title { get; init; } = "";
    public string Detail { get; set; } = "";
    public TransferState State { get; set; }
    public double Progress { get; set; }
    public DateTime CreatedUtc { get; init; }
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>
/// 传输/整理的可视化记录。只保存在内存里，有上限，不会无限增长。
/// 任何 UI 刷新都只是读快照，不影响上传/整理主流程。
/// </summary>
public static class TransferCenter
{
    private const int MaxRecords = 200;
    private const int MaxDoneRecords = 80;

    private static readonly object Lock = new();
    private static readonly List<TransferRecord> Records = new();

    public static event Action? Changed;

    public static string Add(
        TransferKind kind,
        string device,
        string title,
        string detail,
        TransferState state = TransferState.Waiting)
    {
        var id = Guid.NewGuid().ToString("N");
        var record = new TransferRecord
        {
            Id = id,
            Kind = kind,
            Device = device,
            Title = title,
            Detail = detail,
            State = state,
            Progress = state == TransferState.Completed ? 100 : 0,
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow,
        };

        lock (Lock)
        {
            Records.Insert(0, record);
            Trim();
        }

        RaiseChanged();
        return id;
    }

    public static void Update(
        string id,
        TransferState state,
        double progress,
        string? detail = null)
    {
        lock (Lock)
        {
            var record = Records.FirstOrDefault(r => r.Id == id);
            if (record is null) return;

            record.State = state;
            record.Progress = Math.Clamp(progress, 0, 100);
            if (detail is not null) record.Detail = detail;
            record.UpdatedUtc = DateTime.UtcNow;

            if (state is TransferState.Completed or TransferState.Failed)
                Trim();
        }

        RaiseChanged();
    }

    /// <summary>把长时间没有 PUT 进度的上传记录移出“正在进行”，避免主机一直显示待上传。</summary>
    public static void ExpireWaiting(TimeSpan maxAge)
    {
        var cutoff = DateTime.UtcNow - maxAge;
        lock (Lock)
        {
            foreach (var record in Records)
            {
                if (record.Kind != TransferKind.Upload) continue;
                if (record.State is not (TransferState.Waiting or TransferState.Running)) continue;
                if (record.UpdatedUtc >= cutoff) continue;

                record.State = TransferState.Failed;
                record.Detail = "等待超时（客户端未继续上传）";
                record.Progress = 100;
                record.UpdatedUtc = DateTime.UtcNow;
            }
            Trim();
        }
        RaiseChanged();
    }

    public static IReadOnlyList<TransferRecord> Snapshot()
    {
        lock (Lock)
            return Records.ToList();
    }

    public static void ClearCompleted()
    {
        lock (Lock)
        {
            Records.RemoveAll(r =>
                r.State is TransferState.Completed or TransferState.Failed);
        }

        RaiseChanged();
    }

    private static void Trim()
    {
        // 过期的未完成记录（超过 30 分钟）视为失败并移出。
        var stale = DateTime.UtcNow.AddMinutes(-30);
        Records.RemoveAll(r =>
            (r.State is TransferState.Waiting or TransferState.Running) &&
            r.UpdatedUtc < stale);

        var done = Records
            .Where(r => r.State is TransferState.Completed or TransferState.Failed)
            .OrderByDescending(r => r.UpdatedUtc)
            .ToList();

        if (done.Count > MaxDoneRecords)
        {
            var remove = done.Skip(MaxDoneRecords).Select(r => r.Id).ToHashSet();
            Records.RemoveAll(r => remove.Contains(r.Id));
        }

        if (Records.Count > MaxRecords)
            Records.RemoveRange(MaxRecords, Records.Count - MaxRecords);
    }

    private static void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }
}
