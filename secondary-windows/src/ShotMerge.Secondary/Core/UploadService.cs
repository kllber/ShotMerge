using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using ShotMerge.Core;

namespace ShotMerge.Secondary;

public sealed class SecondaryStatus
{
    public bool Running { get; init; }
    public bool ConnectionConfigured { get; init; }
    public bool Configured { get; init; }
    public string Host { get; init; } = "";
    public int Port { get; init; }
    public string DeviceName { get; init; } = "";
    public string ScreenshotRoot { get; init; } = "";
    public bool Paused { get; init; }
    public bool AutoUpload { get; init; }
    public int QueueCount { get; init; }
    public int Pending { get; init; }
    public int Uploading { get; init; }
    public int Uploaded { get; init; }
    public int SessionUploaded { get; init; }
    public int Conflict { get; init; }
    public int SessionConflict { get; init; }
    public int Failed { get; init; }
    public int SessionFailed { get; init; }
    public int HostMissing { get; init; }
    public int Excluded { get; init; }
    public int Invalid { get; init; }
    public int Gone { get; init; }
    public int Deleted { get; init; }
    public string CurrentFile { get; init; } = "";
    public string LastError { get; init; } = "";
    public string WatchError { get; init; } = "";
    public int ScanTotal { get; init; }
    public int ScanValid { get; init; }
    public int ScanSkipped { get; init; }
    public DateTime? ScanAtUtc { get; init; }
    public IReadOnlyList<string> WaitingGames { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RunningGames { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Windows 次端的监听、排队、上传、排除名单、校验和游戏退出优先逻辑。
///
/// 性能边界：
/// - 空闲时不枚举进程、不扫描目录、不加载图片；
/// - 只有存在待判定截图时才检测游戏；
/// - 上传按文件流式读取，内存占用不随文件大小增加；
/// - 只在打开本机相册时解码缩略图，不在后台加载。
/// </summary>
public sealed class UploadService : IAsyncDisposable
{
    private const int PriorityGameExit = 0;
    private const int PriorityManual = 10;
    private const int PriorityNormal = 100;
    private const int MaxRetry = 6;
    private const int MaxChunk = 4 * 1024 * 1024;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".avif",
        ".jxr", ".jxl", ".exr", ".hdr",
    };

    private readonly ConfigStore _configStore;
    private readonly StateStore _state;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _queueGate = new();
    private readonly PriorityQueue<QueueItem, (int Priority, long Seq)> _queue = new();
    private readonly Dictionary<string, int> _queued =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<long, DateTime> _waitingGames = new();
    private readonly ConcurrentDictionary<long, string> _appNames = new();
    private readonly SemaphoreSlim _candidateSignal = new(0, 1);
    private IReadOnlyList<string> _runningGames = Array.Empty<string>();
    private DateTime _runningGamesAtUtc = DateTime.MinValue;
    private int _sessionUploaded;
    private int _sessionConflict;
    private int _sessionFailed;
    private readonly SemaphoreSlim _gameSignal = new(0, 1);
    private readonly ConcurrentDictionary<string, DateTime> _candidates =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly List<Task> _workers = new();
    private CancellationTokenSource? _cts;
    private FileSystemWatcher? _watcher;
    private Task? _candidateTask;
    private Task? _gameTask;
    private HostClient? _host;
    private PingService? _ping;
    private SemaphoreSlim _workSignal = new(0);
    private HashSet<string> _excluded = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _excludedAtUtc = DateTime.MinValue;
    private long _seq;
    private bool _started;
    private bool _stopping;
    private string _currentFile = "";
    private string _lastError = "";
    private string _watchError = "";
    private int _scanTotal;
    private int _scanValid;
    private int _scanSkipped;
    private DateTime? _scanAtUtc;

    public UploadService(ConfigStore configStore, StateStore state)
    {
        _configStore = configStore;
        _state = state;
    }

    public event Action<SecondaryStatus>? StatusChanged;

    private SecondaryConfig Config => _configStore.Config;

    public bool IsRunning => _started;

    public async Task StartAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_started) return;
            _started = true;
            _stopping = false;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;

            _state.ResetInflight();
            _host?.Dispose();
            _host = Config.IsConfigured ? new HostClient(Config) : null;
            if (_host is not null) _host.DeviceNameForRequest = Config.DeviceName;

            _ping?.Dispose();
            _ping = new PingService();
            _ping.Start(Config.Token, Config.DeviceName);

            lock (_queueGate)
            {
                _queue.Clear();
                _queued.Clear();
            }
            _waitingGames.Clear();
            _appNames.Clear();
            _excluded.Clear();
            _excludedAtUtc = DateTime.MinValue;
            _workSignal = new SemaphoreSlim(0);

            StartWatcher();
            _candidateTask = Task.Run(() => CandidateLoopAsync(ct), ct);
            _gameTask = Task.Run(() => GameMonitorLoopAsync(ct), ct);

            for (var i = 0; i < Math.Clamp(Config.UploadConcurrency, 1, 2); i++)
                _workers.Add(Task.Run(() => WorkerLoopAsync(ct), ct));

            await RefreshExclusionsAsync(force: true, ct).ConfigureAwait(false);
            PruneMissingPending();
            PruneOutsideRoot();

            if (Config.ScanOnStart && !string.IsNullOrWhiteSpace(Config.ScreenshotRoot))
                await ScanAsync().ConfigureAwait(false);

            SecondaryLog.Info(
                $"次端启动：host={Config.Host}:{Config.Port} device={Config.DeviceName} root={Config.ScreenshotRoot}");
            RaiseStatus();
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_started) return;
            _started = false;
            _stopping = true;
            _cts?.Cancel();

            StopWatcher();
            try { _candidateSignal.Release(); } catch (SemaphoreFullException) { }
            try { _gameSignal.Release(); } catch (SemaphoreFullException) { }
            for (var i = 0; i < Math.Max(1, _workers.Count); i++)
                try { _workSignal.Release(); } catch (SemaphoreFullException) { }

            var tasks = _workers.ToList();
            if (_candidateTask is not null) tasks.Add(_candidateTask);
            if (_gameTask is not null) tasks.Add(_gameTask);

            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { SecondaryLog.Warn("次端停止时任务异常：" + ex.Message); }

            _workers.Clear();
            _candidateTask = null;
            _gameTask = null;
            _host?.Dispose();
            _host = null;
            _ping?.Dispose();
            _ping = null;
            _state.SaveNow();
            _cts?.Dispose();
            _cts = null;
            SecondaryLog.Info("次端已停止");
            RaiseStatus();
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task RestartAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await StartAsync().ConfigureAwait(false);
    }

    public async Task<SecondaryStatus> GetStatusAsync()
    {
        await Task.Yield();
        return GetStatus();
    }

    public SecondaryStatus GetStatus()
    {
        var counts = _state.Counts();
        var waiting = _waitingGames.Keys
            .Select(id => _appNames.GetValueOrDefault(id, "AppID " + id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.CurrentCulture)
            .ToList();

        return new SecondaryStatus
        {
            Running = _started,
            ConnectionConfigured = Config.IsConnectionConfigured,
            Configured = Config.IsConfigured,
            Host = Config.Host,
            Port = Config.Port,
            DeviceName = Config.DeviceName,
            ScreenshotRoot = Config.ScreenshotRoot,
            Paused = Config.Paused,
            AutoUpload = Config.AutoUpload,
            QueueCount = GetQueueCount(),
            Pending = Sum(counts, "pending", "failed", "uploading"),
            Uploading = counts.GetValueOrDefault("uploading"),
            Uploaded = counts.GetValueOrDefault("uploaded"),
            SessionUploaded = Volatile.Read(ref _sessionUploaded),
            Conflict = counts.GetValueOrDefault("conflict"),
            SessionConflict = Volatile.Read(ref _sessionConflict),
            Failed = counts.GetValueOrDefault("failed"),
            SessionFailed = Volatile.Read(ref _sessionFailed),
            HostMissing = counts.GetValueOrDefault("host_missing"),
            Excluded = counts.GetValueOrDefault("excluded"),
            Invalid = counts.GetValueOrDefault("invalid"),
            Gone = counts.GetValueOrDefault("gone"),
            Deleted = counts.GetValueOrDefault("deleted"),
            CurrentFile = _currentFile,
            LastError = _lastError,
            WatchError = _watchError,
            ScanTotal = _scanTotal,
            ScanValid = _scanValid,
            ScanSkipped = _scanSkipped,
            ScanAtUtc = _scanAtUtc,
            WaitingGames = waiting,
            RunningGames = _runningGames,
        };
    }

    /// <summary>同步页最近记录：按最后更新时间倒序。</summary>
    public IReadOnlyList<FileRecord> GetRecentRecords(int limit = 100) =>
        _state.Recent(limit);

    /// <summary>
    /// 只读检测当前运行中的 Steam 游戏。窗口可见时每 20 秒调用一次；
    /// 不在隐藏到托盘时轮询。复用主端 SteamGameLibrary 的缓存。
    /// </summary>
    public async Task RefreshRunningGamesAsync(bool force = false)
    {
        var now = DateTime.UtcNow;
        if (!force && now - _runningGamesAtUtc < TimeSpan.FromSeconds(20)) return;

        if (!OperatingSystem.IsWindows())
        {
            _runningGames = Array.Empty<string>();
            _runningGamesAtUtc = now;
            RaiseStatus();
            return;
        }

        _runningGamesAtUtc = now;
        try
        {
            var games = await Task.Run(() => GameProbe.GetRunningGames()).ConfigureAwait(false);
            _runningGames = games
                .Select(x => x.Name)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.CurrentCultureIgnoreCase)
                .OrderBy(x => x, StringComparer.CurrentCulture)
                .ToList();
        }
        catch (Exception ex)
        {
            SecondaryLog.Warn("检测运行中的游戏失败：" + ex.Message);
            _runningGames = Array.Empty<string>();
        }
        RaiseStatus();
    }

    public async Task SetPausedAsync(bool paused)
    {
        Config.Paused = paused;
        _configStore.Save();
        if (!paused)
        {
            for (var i = 0; i < Math.Max(1, _workers.Count); i++)
                try { _workSignal.Release(); } catch (SemaphoreFullException) { }
        }
        RaiseStatus();
        await Task.Yield();
    }

    public async Task<SecondaryStatus> TestConnectionAsync()
    {
        var result = await TestConnectionAsync(
            Config.Host, Config.Port, Config.Token, Config.DeviceName).ConfigureAwait(false);
        if (!result.Ok) return SetError(result.Message);
        _lastError = "";
        RaiseStatus();
        return GetStatus();
    }

    /// <summary>
    /// 用“当前表单值”直接测试连接，不依赖先保存、不依赖截图目录。
    /// 这样填错 IP/端口/访问令牌时会返回真实网络错误，而不是误报“未填写”。
    /// </summary>
    public async Task<(bool Ok, string Message)> TestConnectionAsync(
        string host,
        int port,
        string token,
        string deviceName)
    {
        var probeConfig = new SecondaryConfig
        {
            Host = host ?? "",
            Port = port,
            Token = token ?? "",
            DeviceName = deviceName ?? "",
            ScreenshotRoot = "",
        };
        probeConfig.Sanitize();

        if (string.IsNullOrWhiteSpace(probeConfig.Host))
            return (false, "测试连接失败：请填写主机 IP。");
        if (probeConfig.Port is < 1 or > 65535)
            return (false, "测试连接失败：端口必须是 1-65535。");
        if (string.IsNullOrWhiteSpace(probeConfig.Token))
            return (false, "测试连接失败：请填写访问令牌。");

        try
        {
            using var probe = new HostClient(probeConfig)
            {
                DeviceNameForRequest = probeConfig.DeviceName,
            };
            await probe.PingAsync(CancellationToken.None).ConfigureAwait(false);
            return (true, "连接成功。");
        }
        catch (Exception ex)
        {
            return (false, "连接失败：" + ex.Message);
        }
    }

    public async Task ScanAsync()
    {
        var root = Config.ScreenshotRoot;
        if (string.IsNullOrWhiteSpace(root))
        {
            _watchError = "未选择截图目录";
            RaiseStatus();
            return;
        }
        if (!Directory.Exists(root))
        {
            _watchError = "目录不存在：" + root;
            RaiseStatus();
            return;
        }

        await RefreshExclusionsAsync(force: false, _cts?.Token ?? CancellationToken.None)
            .ConfigureAwait(false);
        PruneMissingPending();
        PruneOutsideRoot();

        var total = 0;
        var valid = 0;
        var skipped = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly))
            {
                if (_cts?.IsCancellationRequested == true) break;
                total++;
                if (!IsSupportedScreenshot(path))
                {
                    skipped++;
                    continue;
                }
                valid++;
                await RegisterFileAsync(path).ConfigureAwait(false);
            }
            _scanTotal = total;
            _scanValid = valid;
            _scanSkipped = skipped;
            _scanAtUtc = DateTime.UtcNow;
            _watchError = "";
            SecondaryLog.Info($"扫描截图目录：{valid} 张，总文件 {total}，跳过 {skipped}");
        }
        catch (Exception ex)
        {
            _watchError = "扫描失败：" + ex.Message;
            SecondaryLog.Warn(_watchError);
        }

        RaiseStatus();
    }

    public async Task ManualUploadAsync()
    {
        await RefreshExclusionsAsync(force: true, _cts?.Token ?? CancellationToken.None)
            .ConfigureAwait(false);
        PruneMissingPending();
        PruneOutsideRoot();
        foreach (var record in _state.Pending())
        {
            _waitingGames.TryRemove(record.AppId, out _);
            Enqueue(record.Path, PriorityManual);
        }
        RaiseStatus();
    }

    public async Task<(int checkedCount, int missing, int errors)> VerifyUploadedAsync()
    {
        if (_host is null || !Config.IsConfigured)
            return (0, 0, 0);

        await RefreshExclusionsAsync(force: true, _cts?.Token ?? CancellationToken.None)
            .ConfigureAwait(false);
        var records = _state.Uploaded().Where(x => !string.IsNullOrWhiteSpace(x.FileId)).ToList();
        var checkedCount = 0;
        var missing = 0;
        var errors = 0;

        foreach (var group in records.GroupBy(x => x.AppId))
        {
            var list = group.ToList();
            for (var start = 0; start < list.Count; start += 400)
            {
                var batch = list.Skip(start).Take(400).ToList();
                var files = batch.Select(x => new ManifestFile
                {
                    FileId = x.FileId!,
                    Name = x.Name,
                    Size = x.Size,
                }).ToList();

                try
                {
                    var response = await _host.ManifestAsync(
                        group.Key,
                        batch.FirstOrDefault()?.AppName ?? "",
                        files,
                        _cts?.Token ?? CancellationToken.None).ConfigureAwait(false);
                    var have = new HashSet<string>(
                        response.Have, StringComparer.OrdinalIgnoreCase);
                    foreach (var record in batch)
                    {
                        checkedCount++;
                        if (have.Contains(record.FileId!)) continue;
                        if (IsExcluded(record.Name))
                            _state.MarkExcluded(record.Path);
                        else if (File.Exists(record.Path))
                            _state.MarkHostMissing(record.Path);
                        else
                            _state.MarkGone(record.Path);
                        missing++;
                    }
                }
                catch (Exception ex)
                {
                    errors += batch.Count;
                    _lastError = "校验已上传失败：" + ex.Message;
                    SecondaryLog.Warn(_lastError);
                }
            }
        }

        RaiseStatus();
        return (checkedCount, missing, errors);
    }

    public async Task<(int queued, int gone)> RequeueHostMissingAsync()
    {
        await RefreshExclusionsAsync(force: true, _cts?.Token ?? CancellationToken.None)
            .ConfigureAwait(false);
        var queued = 0;
        var gone = 0;
        foreach (var record in _state.HostMissing())
        {
            if (IsExcluded(record.Name))
            {
                _state.MarkExcluded(record.Path);
                continue;
            }
            if (File.Exists(record.Path) && IsUnderRoot(record.Path))
            {
                _state.MarkPending(record.Path);
                Enqueue(record.Path, PriorityManual);
                queued++;
            }
            else
            {
                _state.MarkGone(record.Path);
                gone++;
            }
        }
        RaiseStatus();
        return (queued, gone);
    }

    public async Task<(int deleted, int errors)> DeleteLocalAsync(IEnumerable<string> paths)
    {
        var deleted = 0;
        var errors = 0;
        foreach (var raw in paths)
        {
            var path = Path.GetFullPath(raw);
            if (!IsUnderRoot(path))
            {
                errors++;
                continue;
            }
            try
            {
                if (File.Exists(path)) File.Delete(path);
                _state.MarkDeleted(path);
                lock (_queueGate) _queued.Remove(path);
                deleted++;
            }
            catch (Exception ex)
            {
                errors++;
                _lastError = "删除本机副本失败：" + ex.Message;
                SecondaryLog.Warn(_lastError);
            }
        }
        RaiseStatus();
        await Task.Yield();
        return (deleted, errors);
    }

    public IReadOnlyList<FileRecord> GetPendingRecords(int limit = 100) =>
        _state.Pending(limit);

    public IReadOnlyList<FileRecord> GetHostMissingRecords() => _state.HostMissing();

    // ------------------------------------------------------------- watcher

    private void StartWatcher()
    {
        var root = Config.ScreenshotRoot;
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            _watchError = string.IsNullOrWhiteSpace(root) ? "未选择截图目录" : "目录不存在";
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = false,
                Filter = "*.*",
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Created += (_, e) => ScheduleCandidate(e.FullPath);
            watcher.Changed += (_, e) => ScheduleCandidate(e.FullPath);
            watcher.Renamed += (sender, e) =>
            {
                _candidates.TryRemove(e.OldFullPath, out _);
                ScheduleCandidate(e.FullPath);
            };
            watcher.Deleted += (sender, e) =>
            {
                _candidates.TryRemove(e.FullPath, out _);
                _ = HandleDeletedAsync(e.FullPath);
            };
            watcher.Error += (_, e) =>
            {
                _watchError = "截图监听异常，已安排安全扫描：" + e.GetException().Message;
                SecondaryLog.Warn(_watchError);
                _ = ScanAsync();
            };
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
            _watchError = "";
        }
        catch (Exception ex)
        {
            _watchError = "截图监听启动失败：" + ex.Message;
            SecondaryLog.Warn(_watchError);
        }
    }

    private void StopWatcher()
    {
        var watcher = _watcher;
        _watcher = null;
        if (watcher is null) return;
        try
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }
        catch { }
    }

    private void ScheduleCandidate(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        _candidates[path] = DateTime.UtcNow;
        try { _candidateSignal.Release(); } catch (SemaphoreFullException) { }
    }

    private async Task CandidateLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await _candidateSignal.WaitAsync(350, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            var now = DateTime.UtcNow;
            foreach (var pair in _candidates)
            {
                if (now - pair.Value < TimeSpan.FromSeconds(1.5)) continue;
                if (!_candidates.TryRemove(pair.Key, out _)) continue;
                try
                {
                    await RegisterFileAsync(pair.Key).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    SecondaryLog.Warn("处理截图事件失败：" + pair.Key + "：" + ex.Message);
                }
            }
        }
    }

    private async Task HandleDeletedAsync(string path)
    {
        var record = _state.Get(path);
        if (record is not null &&
            record.Status is "pending" or "uploading" or "failed" or "host_missing" or "invalid")
            _state.MarkGone(path);
        lock (_queueGate) _queued.Remove(path);
        RaiseStatus();
        await Task.Yield();
    }

    // ------------------------------------------------------------- scan/register

    private async Task RegisterFileAsync(string path)
    {
        if (!File.Exists(path)) return;
        var info = new FileInfo(path);
        if (!IsSupportedScreenshot(info.Name)) return;

        var full = Path.GetFullPath(path);
        if (!IsUnderRoot(full)) return;

        if (!ScreenshotName.TryParse(info.Name, out var appId)) return;

        var appName = GameProbe.TryGetGameName(appId) ?? "";
        if (!string.IsNullOrWhiteSpace(appName)) _appNames[appId] = appName;
        var record = _state.UpsertSeen(
            full, appId, info.Name, info.Length, info.LastWriteTimeUtc, appName);

        if (info.Length == 0)
        {
            _state.MarkInvalid(full, "文件为 0 字节，跳过上传");
            RaiseStatus();
            return;
        }

        if (IsExcluded(info.Name))
        {
            _state.MarkExcluded(full);
            RaiseStatus();
            return;
        }

        if (!Config.AutoUpload || record.Status is "uploaded" or "conflict" or "gone" or "excluded")
        {
            RaiseStatus();
            return;
        }

        if (record.Status is not ("pending" or "failed")) return;

        var running = await Task.Run(() => GameProbe.IsAppRunning(appId)).ConfigureAwait(false);
        if (running == true)
        {
            _waitingGames[appId] = DateTime.UtcNow;
            SignalGameMonitor();
            RaiseStatus();
            return;
        }

        if (running is null && DateTime.UtcNow - record.MtimeUtc < TimeSpan.FromSeconds(10))
        {
            // 无法判断游戏状态：先等 10 秒，避免游戏刚启动/Steam 状态尚未写入时过早上传。
            _waitingGames[appId] = DateTime.UtcNow;
            SignalGameMonitor();
            RaiseStatus();
            return;
        }

        Enqueue(full, PriorityNormal);
        RaiseStatus();
    }

    private async Task GameMonitorLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (_waitingGames.IsEmpty)
            {
                try { await _gameSignal.WaitAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            try { await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            foreach (var pair in _waitingGames)
            {
                bool? running;
                try
                {
                    running = await Task.Run(() => GameProbe.IsAppRunning(pair.Key))
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    SecondaryLog.Warn("检测游戏退出失败：" + pair.Key + "：" + ex.Message);
                    continue;
                }

                var quietEnough = running is null &&
                                  DateTime.UtcNow - pair.Value >= TimeSpan.FromSeconds(10);
                if (running == true || (running is null && !quietEnough)) continue;

                _waitingGames.TryRemove(pair.Key, out _);
                foreach (var record in _state.Pending(appId: pair.Key))
                    Enqueue(record.Path, PriorityGameExit);
                RaiseStatus();
            }
        }
    }

    private void SignalGameMonitor()
    {
        try { _gameSignal.Release(); } catch (SemaphoreFullException) { }
    }

    // ------------------------------------------------------------- exclusions

    private async Task RefreshExclusionsAsync(bool force, CancellationToken ct)
    {
        if (_host is null || !Config.IsConfigured) return;
        var now = DateTime.UtcNow;
        if (!force && now - _excludedAtUtc < TimeSpan.FromSeconds(60)) return;

        try
        {
            var names = await _host.ExclusionsAsync(ct).ConfigureAwait(false);
            _excluded = names;
            _excludedAtUtc = now;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // 失败也进入冷却，避免每张图都重试网络请求。
            _excludedAtUtc = now.AddSeconds(-45);
            SecondaryLog.Warn("获取主机器排除名单失败：" + ex.Message);
        }
    }

    private bool IsExcluded(string name) => _excluded.Contains(name);

    // ------------------------------------------------------------- queue/workers

    private void Enqueue(string path, int priority)
    {
        if (string.IsNullOrWhiteSpace(path) || _stopping) return;
        lock (_queueGate)
        {
            if (_queued.TryGetValue(path, out var old) && old <= priority) return;
            _queued[path] = priority;
            _queue.Enqueue(new QueueItem(path, priority), (priority, ++_seq));
        }
        try { _workSignal.Release(); } catch (SemaphoreFullException) { }
    }

    private async Task WorkerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (Config.Paused)
            {
                await WaitIfPausedAsync(ct).ConfigureAwait(false);
                try { _workSignal.Release(); } catch (SemaphoreFullException) { }
                continue;
            }

            try { await _workSignal.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            if (Config.Paused) continue;
            if (!TryDequeue(out var item) || item is null) continue;

            try
            {
                await UploadPathAsync(item.Path, item.Priority, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _lastError = "上传任务异常：" + ex.Message;
                SecondaryLog.Warn(_lastError);
                RaiseStatus();
            }
        }
    }

    private bool TryDequeue(out QueueItem? item)
    {
        lock (_queueGate)
        {
            while (_queue.TryDequeue(out var queued, out _))
            {
                if (_queued.TryGetValue(queued.Path, out var current) &&
                    current == queued.Priority)
                {
                    _queued.Remove(queued.Path);
                    item = queued;
                    return true;
                }
            }
            item = null;
            return false;
        }
    }

    private async Task WaitIfPausedAsync(CancellationToken ct)
    {
        while (Config.Paused && !ct.IsCancellationRequested)
            await Task.Delay(300, ct).ConfigureAwait(false);
    }

    private async Task UploadPathAsync(string path, int priority, CancellationToken ct)
    {
        var record = _state.Get(path);
        if (record is null) return;
        if (record.Status is "uploaded" or "conflict" or "gone" or "deleted" or "excluded")
            return;

        if (record.Size == 0)
        {
            _state.MarkInvalid(path, "文件为 0 字节，跳过上传");
            return;
        }

        if (!File.Exists(path))
        {
            _state.MarkGone(path);
            return;
        }
        if (!IsUnderRoot(path))
        {
            _state.MarkGone(path);
            return;
        }
        if (!IsSupportedScreenshot(path))
            return;
        if (!ScreenshotName.TryParse(Path.GetFileName(path), out var appId))
            return;

        if (_host is null || !Config.IsConfigured)
        {
            _state.MarkFailed(path, "未配置主机/令牌/截图目录", record.RetryCount);
            _lastError = "未配置主机、令牌或截图目录";
            RaiseStatus();
            return;
        }

        try
        {
            await RefreshExclusionsAsync(force: false, ct).ConfigureAwait(false);
            if (IsExcluded(record.Name))
            {
                _state.MarkExcluded(path);
                return;
            }

            var info = new FileInfo(path);
            if (!info.Exists)
            {
                _state.MarkGone(path);
                return;
            }

            if (info.Length != record.Size ||
                Math.Abs((info.LastWriteTimeUtc - record.MtimeUtc).TotalSeconds) > 0.001)
            {
                record = _state.UpsertSeen(
                    path, appId, info.Name, info.Length, info.LastWriteTimeUtc, record.AppName);
                if (record.Status == "uploaded") return;
            }

            var fileId = record.FileId;
            if (string.IsNullOrWhiteSpace(fileId))
            {
                fileId = await HashFileAsync(path, ct).ConfigureAwait(false);
                _state.SetHash(path, fileId);
            }

            var appName = !string.IsNullOrWhiteSpace(record.AppName)
                ? record.AppName
                : GameProbe.TryGetGameName(appId) ?? "";
            var response = await _host.ManifestAsync(
                appId,
                appName,
                new[]
                {
                    new ManifestFile { FileId = fileId, Name = record.Name, Size = record.Size },
                },
                ct).ConfigureAwait(false);

            if (response.Excluded.Any(x => string.Equals(x, record.Name, StringComparison.OrdinalIgnoreCase)))
            {
                _state.MarkExcluded(path);
                return;
            }

            if (response.Have.Any(x => string.Equals(x, fileId, StringComparison.OrdinalIgnoreCase)))
            {
                _state.MarkUploaded(path);
                Interlocked.Increment(ref _sessionUploaded);
                return;
            }

            if (!response.Missing.Any(x => string.Equals(x.FileId, fileId, StringComparison.OrdinalIgnoreCase)))
                throw new HostException("主机既没有 have 也没有 missing 该文件");

            var offset = await _host.HeadAsync(fileId, ct).ConfigureAwait(false);
            if (offset >= record.Size && record.Size > 0) offset = 0;

            _state.Mark(path, "uploading");
            _state.SetOffset(path, offset);
            _currentFile = record.Name;
            RaiseStatus();

            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                1, FileOptions.SequentialScan);
            stream.Seek(offset, SeekOrigin.Begin);

            var buffer = new byte[Math.Min(Config.ChunkSize, MaxChunk)];
            var sent = offset;
            while (sent < record.Size)
            {
                ct.ThrowIfCancellationRequested();
                if (Config.Paused || _stopping)
                {
                    _state.MarkPending(path);
                    Enqueue(path, priority);
                    return;
                }
                if (!File.Exists(path))
                {
                    _state.MarkGone(path);
                    return;
                }
                if (!IsUnderRoot(path))
                {
                    _state.MarkGone(path);
                    return;
                }

                var wanted = (int)Math.Min(buffer.Length, record.Size - sent);
                var read = await stream.ReadAsync(buffer.AsMemory(0, wanted), ct)
                    .ConfigureAwait(false);
                if (read <= 0)
                    throw new IOException("读取截图时提前结束");

                var end = sent + read;
                var result = await _host.PutAsync(
                    fileId, buffer[..read], sent, end, record.Size, ct).ConfigureAwait(false);
                sent = end;
                _state.SetOffset(path, sent);

                if (result.Status == 202) continue;
                if (result.Status != 200)
                    throw new HostException("上传返回 HTTP " + result.Status);

                switch (result.Outcome)
                {
                    case "Excluded":
                        _state.MarkExcluded(path);
                        _lastError = "";
                        return;
                    case "Conflict":
                        _state.MarkConflict(path, "同名不同内容，主机未覆盖");
                        Interlocked.Increment(ref _sessionConflict);
                        _lastError = "冲突：" + record.Name;
                        return;
                    case "Added":
                    case "Duplicate":
                        _state.MarkUploaded(path);
                        Interlocked.Increment(ref _sessionUploaded);
                        _lastError = "";
                        return;
                    default:
                        throw new HostException("未知上传结果：" + result.Outcome);
                }
            }

            throw new HostException("上传结束但主机没有返回完成结果");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _state.MarkPending(path);
        }
        catch (Exception ex)
        {
            var retry = record.RetryCount + 1;
            Interlocked.Increment(ref _sessionFailed);
            _lastError = ex.Message;
            if (retry <= MaxRetry)
            {
                _state.MarkFailed(path, ex.Message, retry);
                ScheduleRetry(path, priority, retry, ct);
            }
            else
            {
                _state.MarkFailed(path, ex.Message, retry);
            }
            SecondaryLog.Warn($"上传失败：{record.Name}: {ex.Message}");
            RaiseStatus();
        }
        finally
        {
            _currentFile = "";
            RaiseStatus();
        }
    }

    private void ScheduleRetry(string path, int priority, int retry, CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(
            Math.Min(300, 5 * Math.Pow(2, Math.Min(retry - 1, 6))));
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
                if (!ct.IsCancellationRequested) Enqueue(path, priority);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { SecondaryLog.Warn("安排重试失败：" + ex.Message); }
        }, CancellationToken.None);
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                1024 * 1024, FileOptions.SequentialScan);
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
        }, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------- prune/path

    private void PruneMissingPending()
    {
        foreach (var record in _state.Pending().Concat(_state.Invalid()))
        {
            if (File.Exists(record.Path)) continue;
            lock (_queueGate) _queued.Remove(record.Path);
            _state.MarkGone(record.Path);
        }
    }

    private void PruneOutsideRoot()
    {
        foreach (var record in _state.Pending().Concat(_state.HostMissing()))
        {
            if (IsUnderRoot(record.Path)) continue;
            lock (_queueGate) _queued.Remove(record.Path);
            _state.MarkGone(record.Path);
        }
    }

    private static bool IsSupportedScreenshot(string pathOrName)
    {
        var name = Path.GetFileName(pathOrName);
        return ImageExtensions.Contains(Path.GetExtension(name)) && ScreenshotName.TryParse(name, out _);
    }

    private bool IsUnderRoot(string path)
    {
        var root = Config.ScreenshotRoot;
        if (string.IsNullOrWhiteSpace(root)) return false;
        try
        {
            var rootFull = Path.GetFullPath(root)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var candidate = Path.GetFullPath(path);
            return candidate.Equals(rootFull, StringComparison.OrdinalIgnoreCase) ||
                   candidate.StartsWith(
                       rootFull + Path.DirectorySeparatorChar,
                       StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private int GetQueueCount()
    {
        lock (_queueGate) return _queued.Count;
    }

    private void RaiseStatus()
    {
        try { StatusChanged?.Invoke(GetStatus()); }
        catch (Exception ex) { SecondaryLog.Warn("发送状态更新失败：" + ex.Message); }
    }

    private SecondaryStatus SetError(string message)
    {
        _lastError = message;
        RaiseStatus();
        return GetStatus();
    }

    private static int Sum(Dictionary<string, int> counts, params string[] keys) =>
        keys.Sum(k => counts.GetValueOrDefault(k));

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _ping?.Dispose();
        _ping = null;
        _lifecycle.Dispose();
        _candidateSignal.Dispose();
        _gameSignal.Dispose();
        _workSignal.Dispose();
    }

    private sealed record QueueItem(string Path, int Priority);
}
