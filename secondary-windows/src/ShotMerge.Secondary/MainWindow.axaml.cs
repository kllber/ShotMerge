using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace ShotMerge.Secondary;

public partial class MainWindow : Window
{
    private readonly ConfigStore _configStore;
    private readonly StateStore _state;
    private readonly UploadService _service;
    private readonly ObservableCollection<AlbumItem> _albumItems = new();
    private readonly ObservableCollection<string> _queueRows = new();
    private readonly List<AlbumFile> _albumFiles = new();
    private readonly DispatcherTimer _gameTimer;

    private CancellationTokenSource? _albumCts;
    private bool _gameRefreshBusy;
    private bool _albumLoading;
    private bool _albumScrollAttached;
    private int _albumLoaded;
    private bool _opened;
    private bool _saving;
    private DateTime _recentClearedAtUtc = DateTime.MinValue;
    private string _view = "overview";

    public MainWindow() : this(App.ConfigStore, App.StateStore, App.Service)
    {
    }

    public MainWindow(ConfigStore configStore, StateStore state, UploadService service)
    {
        _configStore = configStore;
        _state = state;
        _service = service;

        InitializeComponent();

        AlbumList.ItemsSource = _albumItems;
        QueueList.ItemsSource = _queueRows;

        _service.StatusChanged += OnStatusChanged;
        AlbumList.Loaded += (_, _) => AttachAlbumScroll();

        _gameTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _gameTimer.Tick += OnGameTimerTick;
        PropertyChanged += OnWindowPropertyChanged;
        Closed += (_, _) => _gameTimer.Stop();

        LoadConfigIntoForm();
        ShowView(_configStore.Config.SetupCompleted ? "overview" : "connection");
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (!string.Equals(e.Property.Name, nameof(IsVisible), StringComparison.Ordinal)) return;
        if (IsVisible) _gameTimer.Start();
        else _gameTimer.Stop();
    }

    private async void OnGameTimerTick(object? sender, EventArgs e)
    {
        if (_gameRefreshBusy || !IsVisible) return;
        _gameRefreshBusy = true;
        try
        {
            await _service.RefreshRunningGamesAsync(force: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            SecondaryLog.Warn("刷新运行游戏失败：" + ex.Message);
        }
        finally
        {
            _gameRefreshBusy = false;
        }
    }

    public void NotifyShown()
    {
        _gameTimer.Start();
        _ = _service.RefreshRunningGamesAsync(force: true);
    }

    public void NotifyHidden() => _gameTimer.Stop();

    private async void OnOpened(object? sender, EventArgs e)
    {
        if (_opened) return;
        _opened = true;

        if (!_configStore.Config.FirstRunNoticeShown)
        {
            var welcome = new FirstRunWindow();
            var accepted = await welcome.ShowDialog<bool>(this);
            if (!accepted)
            {
                App.RequestExit();
                return;
            }
            _configStore.SetFirstRunNoticeShown();
        }

        try
        {
            await _service.StartAsync();
            await _service.RefreshRunningGamesAsync(force: true);
            UpdateStatus(_service.GetStatus());
        }
        catch (Exception ex)
        {
            SetStatusMessage("启动失败：" + ex.Message, SettingsStatusText);
        }

        _gameTimer.Start();
        // “最小化到托盘”只用于开机自启；手动双击启动始终先显示主窗口。
        if (App.IsAutoStartLaunch && _configStore.Config.StartMinimized &&
            _configStore.Config.SetupCompleted)
        {
            Hide();
            NotifyHidden();
        }
        else
        {
            NotifyShown();
        }
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (App.IsExiting) return;

        if (_configStore.Config.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            NotifyHidden();
            return;
        }

        e.Cancel = true;
        App.RequestExit();
    }

    // ------------------------------------------------------------- navigation

    private void OnNavOverview(object? sender, RoutedEventArgs e) => ShowView("overview");
    private void OnNavConnection(object? sender, RoutedEventArgs e) => ShowView("connection");
    private void OnNavRoot(object? sender, RoutedEventArgs e) => ShowView("root");
    private void OnNavSync(object? sender, RoutedEventArgs e) => ShowView("sync");
    private void OnNavSettings(object? sender, RoutedEventArgs e) => ShowView("settings");

    private async void OnNavAlbum(object? sender, RoutedEventArgs e)
    {
        try
        {
            ShowView("album");
            await RefreshAlbumAsync();
        }
        catch (OperationCanceledException)
        {
            // 用户快速切页/重复点相册时旧加载被取消，属于正常情况。
        }
        catch (Exception ex)
        {
            SecondaryLog.Warn("打开本机相册失败：" + ex.Message);
            SetStatusMessage("打开本机相册失败：" + ex.Message, AlbumSummaryText);
        }
    }

    private void ShowView(string view)
    {
        _view = view;
        OverviewView.IsVisible = view == "overview";
        ConnectionView.IsVisible = view == "connection";
        RootView.IsVisible = view == "root";
        SyncView.IsVisible = view == "sync";
        AlbumView.IsVisible = view == "album";
        SettingsView.IsVisible = view == "settings";

        SetActive(NavOverview, view == "overview");
        SetActive(NavConnection, view == "connection");
        SetActive(NavRoot, view == "root");
        SetActive(NavSync, view == "sync");
        SetActive(NavAlbum, view == "album");
        SetActive(NavSettings, view == "settings");

        (PageTitle.Text, PageSubtitle.Text) = view switch
        {
            "connection" => ("连接主机", "配置主要机器版本的局域网连接"),
            "root" => ("截图目录", "选择本机 Steam 外部副本目录"),
            "sync" => ("同步与上传", "查看队列、校验已上传和重新上传主机缺失"),
            "album" => ("本机相册", "只显示本机当前截图目录，不读取主机器归档"),
            "settings" => ("设置", "启动行为和关于信息"),
            _ => ("概览", "把本机截图上传到主要机器版本"),
        };

        if (view == "sync") RefreshQueueRows();
        if (view != "album") CloseAlbumPage();
    }

    private static void SetActive(Button button, bool active)
    {
        if (active)
        {
            if (!button.Classes.Contains("active")) button.Classes.Add("active");
        }
        else
        {
            button.Classes.Remove("active");
        }
    }

    // ------------------------------------------------------------- config form

    private void LoadConfigIntoForm()
    {
        var c = _configStore.Config;
        HostBox.Text = c.Host;
        PortBox.Text = c.Port.ToString();
        TokenBox.Text = c.Token;
        DeviceBox.Text = c.DeviceName;
        RootBox.Text = c.ScreenshotRoot;
        AutoUploadCheck.IsChecked = c.AutoUpload;
        ScanOnStartCheck.IsChecked = c.ScanOnStart;
        StartWithWindowsCheck.IsChecked = c.StartWithWindows;
        StartMinimizedCheck.IsChecked = c.StartMinimized;
        CloseToTrayCheck.IsChecked = c.CloseToTray;

        ConcurrencyBox.SelectedIndex = c.UploadConcurrency >= 2 ? 1 : 0;
        ChunkBox.SelectedIndex = c.ChunkSize >= 4 * 1024 * 1024
            ? 2
            : c.ChunkSize >= 2 * 1024 * 1024 ? 1 : 0;
    }

    private async void OnSaveSettings(object? sender, RoutedEventArgs e) =>
        await SaveSettingsAsync(markConfigured: true);

    private void OnAutoStartToggle(object? sender, RoutedEventArgs e)
    {
        if (!AutoStartService.CanRegister)
        {
            ShowActionResult(
                "当前不是发布版，不能修改 Windows 开机启动项；请使用解压后的 ShotMerge.Secondary.exe。",
                false);
            return;
        }

        var enabled = StartWithWindowsCheck.IsChecked == true;
        if (!AutoStartService.TrySet(enabled, out var error))
        {
            StartWithWindowsCheck.IsChecked = !enabled;
            ShowActionResult("修改开机自启动失败：" + error, false);
            return;
        }

        _configStore.Config.StartWithWindows = enabled;
        _configStore.Save();
        ShowActionResult(
            enabled ? "已开启 Windows 开机自启动。" : "已关闭 Windows 开机自启动。",
            true);
    }

    private async Task<bool> SaveSettingsAsync(bool markConfigured)
    {
        if (_saving) return false;
        _saving = true;
        try
        {
            if (!int.TryParse(PortBox.Text, out var port) || port is < 1 or > 65535)
            {
                ShowActionResult("保存失败：端口必须是 1-65535。", false);
                return false;
            }

            var c = _configStore.Config;
            var oldRoot = c.ScreenshotRoot;
            c.Host = HostBox.Text ?? "";
            c.Port = port;
            c.Token = TokenBox.Text ?? "";
            c.DeviceName = DeviceBox.Text ?? "";
            c.ScreenshotRoot = RootBox.Text ?? "";
            c.AutoUpload = AutoUploadCheck.IsChecked == true;
            c.ScanOnStart = ScanOnStartCheck.IsChecked == true;
            c.UploadConcurrency = ConcurrencyBox.SelectedIndex >= 1 ? 2 : 1;
            c.ChunkSize = ChunkBox.SelectedIndex switch
            {
                1 => 2 * 1024 * 1024,
                2 => 4 * 1024 * 1024,
                _ => 1024 * 1024,
            };
            c.StartWithWindows = StartWithWindowsCheck.IsChecked == true;
            c.StartMinimized = StartMinimizedCheck.IsChecked == true;
            c.CloseToTray = CloseToTrayCheck.IsChecked == true;
            c.Sanitize();

            var rootExists = string.IsNullOrWhiteSpace(c.ScreenshotRoot) ||
                             Directory.Exists(c.ScreenshotRoot);
            var saveMessage = rootExists
                ? "设置已保存。"
                : "设置已保存；但截图目录不存在：" + c.ScreenshotRoot;

            // 连接测试不依赖截图目录；只有目录真实存在且连接字段完整时才标记设置完成。
            if (markConfigured && c.IsConfigured && rootExists)
                c.SetupCompleted = true;
            _configStore.Save();
            LoadConfigIntoForm();

            if (AutoStartService.CanRegister && (c.SetupCompleted || !c.StartWithWindows))
            {
                if (!AutoStartService.Reconcile(c.StartWithWindows, out var autoStartError))
                    SetStatusMessage("开机自启动同步失败：" + autoStartError, SettingsStatusText);
            }

            if (_service.IsRunning) await _service.RestartAsync();
            else await _service.StartAsync();

            UpdateStatus(_service.GetStatus());
            ShowActionResult(saveMessage, rootExists);
            if (oldRoot != c.ScreenshotRoot)
                _ = RefreshAlbumAsync();
            return true;
        }
        catch (Exception ex)
        {
            ShowActionResult("保存失败：" + ex.Message, false);
            SecondaryLog.Warn("保存次端设置失败：" + ex.Message);
            return false;
        }
        finally
        {
            _saving = false;
        }
    }

    private async void OnTestConnection(object? sender, RoutedEventArgs e)
    {
        if (!TryReadConnectionForm(out var host, out var port, out var token, out var device, out var formError))
        {
            ShowActionResult(formError, false);
            return;
        }

        ShowActionResult("正在测试连接…", true);
        var result = await _service.TestConnectionAsync(host, port, token, device);
        var message = result.Message;
        if (result.Ok && string.IsNullOrWhiteSpace(RootBox.Text))
            message = "连接成功；请继续在“截图目录”页选择本机截图目录。";
        ShowActionResult(message, result.Ok);
    }

    private bool TryReadConnectionForm(
        out string host,
        out int port,
        out string token,
        out string device,
        out string error)
    {
        host = HostBox.Text?.Trim() ?? "";
        token = TokenBox.Text?.Trim() ?? "";
        device = DeviceBox.Text?.Trim() ?? "";
        error = "";
        if (!int.TryParse(PortBox.Text, out port) || port is < 1 or > 65535)
        {
            error = "测试连接失败：端口必须是 1-65535。";
            return false;
        }
        if (string.IsNullOrWhiteSpace(host))
        {
            error = "测试连接失败：请填写主机 IP。";
            return false;
        }
        if (string.IsNullOrWhiteSpace(token))
        {
            error = "测试连接失败：请填写访问令牌。";
            return false;
        }
        return true;
    }

    private void ShowActionResult(string message, bool ok)
    {
        // 同一个动作的反馈同步到各个页面状态位，避免“按钮点了没反应”。
        ConnectionStatusText.Text = message;
        OverviewActionStatusText.Text = message;
        RootStatusText.Text = message;
        SettingsStatusText.Text = message;
        SyncStatusText.Text = message;
        SecondaryLog.Info((ok ? "操作成功：" : "操作失败：") + message);
    }

    private async void OnBrowseRoot(object? sender, RoutedEventArgs e)
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions
                {
                    Title = "选择本机截图目录",
                    AllowMultiple = false,
                });
            if (folders.Count == 0) return;
            RootBox.Text = folders[0].Path.LocalPath;
            SetStatusMessage("已选择目录，请点击“保存设置”生效。", RootStatusText);
        }
        catch (Exception ex)
        {
            SetStatusMessage("选择目录失败：" + ex.Message, RootStatusText);
        }
    }

    private void OnOpenRoot(object? sender, RoutedEventArgs e) =>
        OpenFolder(RootBox.Text, RootStatusText);

    private void OnOpenAlbumFolder(object? sender, RoutedEventArgs e) =>
        OpenFolder(_configStore.Config.ScreenshotRoot, AlbumSummaryText);

    private void OnOpenLogFolder(object? sender, RoutedEventArgs e)
    {
        var folder = Path.GetDirectoryName(SecondaryPaths.LogPath);
        try
        {
            SecondaryPaths.Ensure();
            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
            {
                Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
                SetStatusMessage("已打开日志目录。", SettingsStatusText);
            }
        }
        catch (Exception ex)
        {
            SetStatusMessage("打开日志目录失败：" + ex.Message, SettingsStatusText);
        }
    }

    private static void OpenFolder(string? root, TextBlock target)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            target.Text = "目录不存在，请先设置本机截图目录。";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo { FileName = root, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            target.Text = "打开目录失败：" + ex.Message;
        }
    }

    // ------------------------------------------------------------- actions

    private async void OnPause(object? sender, RoutedEventArgs e)
    {
        try
        {
            await _service.SetPausedAsync(!_configStore.Config.Paused);
            UpdateStatus(_service.GetStatus());
            ShowActionResult(
                _configStore.Config.Paused ? "已暂停上传。" : "已继续上传。",
                true);
        }
        catch (Exception ex)
        {
            ShowActionResult("切换暂停状态失败：" + ex.Message, false);
        }
    }

    private async void OnScan(object? sender, RoutedEventArgs e)
    {
        if (!await SaveSettingsAsync(markConfigured: false)) return;
        var root = RootBox.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            ShowActionResult("扫描失败：请先在“截图目录”页选择有效目录并保存。", false);
            return;
        }
        await _service.ScanAsync();
        ShowActionResult("扫描完成。", true);
    }

    private async void OnManualUpload(object? sender, RoutedEventArgs e)
    {
        if (!await SaveSettingsAsync(markConfigured: false)) return;
        if (!_configStore.Config.IsConnectionConfigured)
        {
            ShowActionResult("无法上传：请先完整填写主机、端口和访问令牌。", false);
            return;
        }
        try
        {
            await _service.ManualUploadAsync();
            ShowActionResult("已触发上传；等待队列中的截图会开始上传。", true);
        }
        catch (Exception ex)
        {
            ShowActionResult("触发上传失败：" + ex.Message, false);
        }
    }

    private async void OnRefreshQueue(object? sender, RoutedEventArgs e)
    {
        RefreshQueueRows();
        ShowActionResult("上传记录已刷新。", true);
        await Task.Yield();
    }

    private void OnClearQueue(object? sender, RoutedEventArgs e)
    {
        _recentClearedAtUtc = DateTime.UtcNow;
        RefreshQueueRows();
        ShowActionResult(
            "已清除列表显示；不会删除主机文件、本机截图或上传状态。",
            true);
    }

    private async void OnVerifyUploaded(object? sender, RoutedEventArgs e)
    {
        if (!await SaveSettingsAsync(markConfigured: false)) return;
        if (!_configStore.Config.IsConnectionConfigured)
        {
            ShowActionResult("校验失败：请先完整填写主机、端口和访问令牌。", false);
            return;
        }
        try
        {
            var (checkedCount, missing, errors) = await _service.VerifyUploadedAsync();
            ShowActionResult(
                $"校验 {checkedCount} 条，主机缺失 {missing} 条，错误 {errors} 条。",
                errors == 0);
            RefreshQueueRows();
        }
        catch (Exception ex)
        {
            ShowActionResult("校验失败：" + ex.Message, false);
        }
    }

    private async void OnRequeueHostMissing(object? sender, RoutedEventArgs e)
    {
        if (!await SaveSettingsAsync(markConfigured: false)) return;
        try
        {
            var (queued, gone) = await _service.RequeueHostMissingAsync();
            ShowActionResult($"重新入队 {queued} 条，源文件缺失 {gone} 条。", true);
            RefreshQueueRows();
        }
        catch (Exception ex)
        {
            ShowActionResult("重新入队失败：" + ex.Message, false);
        }
    }

    private void RefreshQueueRows()
    {
        _queueRows.Clear();
        var threshold = _recentClearedAtUtc;
        foreach (var record in _service.GetRecentRecords(100)
                     .Where(x => threshold == DateTime.MinValue ||
                                 x.UpdatedUtc > threshold ||
                                 x.Status is "pending" or "uploading"))
        {
            var error = string.IsNullOrWhiteSpace(record.LastError)
                ? ""
                : " · " + record.LastError;
            _queueRows.Add(
                $"{record.Name}  ·  {StatusLabel(record.Status)}  ·  " +
                $"{record.UpdatedUtc.ToLocalTime():MM-dd HH:mm:ss}{error}");
        }

        if (_queueRows.Count == 0)
            _queueRows.Add("暂无记录。");
    }

    private static string StatusLabel(string status) => status switch
    {
        "pending" => "待上传",
        "uploading" => "上传中",
        "uploaded" => "已上传",
        "conflict" => "冲突",
        "failed" => "失败",
        "host_missing" => "主机缺失",
        "excluded" => "已排除",
        "invalid" => "无效",
        "gone" => "源文件缺失",
        "deleted" => "本机已删除",
        _ => status,
    };

    private void UpdateStatus(SecondaryStatus status)
    {
        var top = !status.ConnectionConfigured
            ? "未配置"
            : !status.Configured
                ? "待选择截图目录"
                : status.Paused
                    ? "已暂停"
                    : status.Running ? "运行中" : "已停止";
        TopStatusText.Text = top;
        SidebarStatusText.Text = top;
        SidebarQueueText.Text = $"待上传 {status.Pending} · 队列 {status.QueueCount}";
        SidebarGameText.Text = status.RunningGames.Count == 0
            ? "未检测到运行中的游戏"
            : "运行中：" + string.Join("、", status.RunningGames);

        OverviewHostText.Text = string.IsNullOrWhiteSpace(status.Host)
            ? "未配置"
            : $"{status.Host}:{status.Port}";
        OverviewDeviceText.Text = status.DeviceName;
        OverviewRootText.Text = string.IsNullOrWhiteSpace(status.ScreenshotRoot)
            ? "未选择"
            : status.ScreenshotRoot;
        OverviewRunningText.Text = status.RunningGames.Count == 0
            ? "未检测到运行中的 Steam 游戏"
            : string.Join("、", status.RunningGames);
        OverviewWaitingText.Text = status.WaitingGames.Count == 0
            ? "无"
            : string.Join("、", status.WaitingGames);
        OverviewPendingText.Text = status.Pending.ToString();
        OverviewUploadedText.Text = status.SessionUploaded.ToString();
        OverviewConflictText.Text = status.SessionConflict.ToString();
        OverviewFailedText.Text = status.SessionFailed.ToString();
        OverviewHostMissingText.Text = status.HostMissing.ToString();
        OverviewExcludedText.Text = status.Excluded.ToString();
        OverviewInvalidText.Text = status.Invalid.ToString();
        OverviewQueueText.Text = status.QueueCount.ToString();
        OverviewHistoryText.Text = $"历史已上传：{status.Uploaded} 张";
        OverviewCurrentText.Text = string.IsNullOrWhiteSpace(status.CurrentFile)
            ? "空闲"
            : status.CurrentFile;
        OverviewErrorText.Text = string.IsNullOrWhiteSpace(status.LastError)
            ? (string.IsNullOrWhiteSpace(status.WatchError) ? "" : status.WatchError)
            : status.LastError;
        PauseButton.Content = status.Paused ? "继续上传" : "暂停上传";

        if (status.ScanAtUtc.HasValue)
            RootStatusText.Text = $"最近扫描：{status.ScanAtUtc.Value.ToLocalTime():HH:mm:ss} · 有效 {status.ScanValid} / 总 {status.ScanTotal}";
        SyncSummaryText.Text =
            $"待上传 {status.Pending} · 本次已上传 {status.SessionUploaded} · 历史已上传 {status.Uploaded} · " +
            $"冲突 {status.Conflict} · 失败 {status.Failed} · 主机缺失 {status.HostMissing}";
        if (_view == "sync") RefreshQueueRows();
    }

    private void OnStatusChanged(SecondaryStatus status)
    {
        Dispatcher.UIThread.Post(() =>
        {
            try { UpdateStatus(status); }
            catch (Exception ex) { SecondaryLog.Warn("刷新状态界面失败：" + ex.Message); }
        });
    }

    // ------------------------------------------------------------- album

    private async Task RefreshAlbumAsync()
    {
        _albumCts?.Cancel();
        _albumCts?.Dispose();
        _albumCts = new CancellationTokenSource();
        var token = _albumCts.Token;

        DisposeAlbumItems();
        _albumFiles.Clear();
        _albumLoaded = 0;
        _albumLoading = false;

        var root = _configStore.Config.ScreenshotRoot;
        if (string.IsNullOrWhiteSpace(root))
        {
            AlbumEmptyText.IsVisible = true;
            AlbumEmptyText.Text = "尚未设置本机截图目录，请先到“截图目录”页选择并保存。";
            AlbumSummaryText.Text = "未设置本机截图目录";
            return;
        }
        if (!Directory.Exists(root))
        {
            AlbumEmptyText.IsVisible = true;
            AlbumEmptyText.Text = "截图目录不存在：" + root;
            AlbumSummaryText.Text = "截图目录不存在";
            return;
        }

        IReadOnlyList<AlbumFile> files;
        try
        {
            files = await Task.Run(() => LocalAlbum.Scan(root), token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            SecondaryLog.Warn("扫描本机相册目录失败：" + ex.Message);
            AlbumEmptyText.IsVisible = true;
            AlbumEmptyText.Text = "扫描相册失败：" + ex.Message;
            AlbumSummaryText.Text = "扫描相册失败";
            return;
        }

        _albumFiles.AddRange(files);
        AlbumEmptyText.IsVisible = files.Count == 0;
        AlbumEmptyText.Text = files.Count == 0
            ? "当前截图目录没有符合命名规则的截图。"
            : "";
        AlbumSummaryText.Text = files.Count == 0
            ? "只显示本机当前截图目录，不读取主机器归档"
            : $"共 {files.Count} 张，按拍摄时间新到旧";

        if (files.Count > 0)
        {
            try { await LoadAlbumPageAsync(token); }
            catch (OperationCanceledException)
            {
                // 用户切走/重新打开相册；当前加载已取消，不弹启动失败。
            }
            catch (Exception ex)
            {
                SecondaryLog.Warn("刷新本机相册失败：" + ex.Message);
                AlbumSummaryText.Text = "刷新相册失败：" + ex.Message;
            }
        }
    }

    private async Task LoadAlbumPageAsync(CancellationToken token)
    {
        if (_albumLoading || _albumLoaded >= _albumFiles.Count || token.IsCancellationRequested)
            return;

        _albumLoading = true;
        try
        {
            var batch = _albumFiles.Skip(_albumLoaded).Take(60).ToList();
            _albumLoaded += batch.Count;
            var items = batch.Select(f => new AlbumItem(f)).ToList();
            foreach (var item in items) _albumItems.Add(item);

            // 缩略图解码限制为 2 并发，避免一次打开相册时大图同时解码造成内存峰值。
            using var gate = new SemaphoreSlim(2, 2);
            var tasks = items.Select(async item =>
            {
                var acquired = false;
                try
                {
                    await gate.WaitAsync(token).ConfigureAwait(false);
                    acquired = true;
                    var bitmap = await LocalAlbum.LoadThumbnailAsync(item.Path, 360, token)
                        .ConfigureAwait(false);
                    if (bitmap is null) return;
                    if (token.IsCancellationRequested)
                    {
                        bitmap.Dispose();
                        return;
                    }
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (token.IsCancellationRequested || !_albumItems.Contains(item))
                            bitmap.Dispose();
                        else item.Thumb = bitmap;
                    });
                }
                catch (OperationCanceledException)
                {
                    // 页面已关闭。
                }
                catch (Exception ex)
                {
                    SecondaryLog.Warn("加载相册缩略图失败：" + ex.Message);
                }
                finally
                {
                    if (acquired) gate.Release();
                }
            }).ToList();

            try { await Task.WhenAll(tasks); }
            catch (OperationCanceledException)
            {
                return;
            }
            AlbumSummaryText.Text =
                $"共 {_albumFiles.Count} 张，已加载 {_albumLoaded} 张";
            AlbumEmptyText.IsVisible = _albumFiles.Count == 0;
        }
        finally
        {
            _albumLoading = false;
        }
    }

    private void AttachAlbumScroll()
    {
        if (_albumScrollAttached) return;
        var scroll = AlbumList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (scroll is null) return;
        scroll.ScrollChanged += OnAlbumScrollChanged;
        _albumScrollAttached = true;
    }

    private void OnAlbumScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer scroll) return;
        if (scroll.Offset.Y + scroll.Viewport.Height < scroll.Extent.Height - 300) return;
        if (_albumLoaded >= _albumFiles.Count || _albumLoading) return;
        var token = _albumCts?.Token ?? CancellationToken.None;
        _ = LoadAlbumPageAsync(token);
    }

    private async void OnRefreshAlbum(object? sender, RoutedEventArgs e)
    {
        try { await RefreshAlbumAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            SecondaryLog.Warn("刷新本机相册失败：" + ex.Message);
            SetStatusMessage("刷新本机相册失败：" + ex.Message, AlbumSummaryText);
        }
    }

    private async void OnDeleteAlbumSelected(object? sender, RoutedEventArgs e)
    {
        var selected = AlbumList.SelectedItems?.OfType<AlbumItem>().ToList() ?? new List<AlbumItem>();
        if (selected.Count == 0)
        {
            SetStatusMessage("请先选择要删除的本机照片。", AlbumSummaryText);
            return;
        }

        try
        {
            var confirm = new ConfirmWindow(
                $"确定删除 {selected.Count} 张本机原照片吗？\n\n只删除本机当前截图目录中的文件，不会影响主要机器版本里已经归档的图片。");
            if (!await confirm.ShowDialog<bool>(this)) return;

            var result = await _service.DeleteLocalAsync(selected.Select(x => x.Path));
            foreach (var item in selected)
            {
                _albumItems.Remove(item);
                _albumFiles.RemoveAll(f =>
                    string.Equals(f.Path, item.Path, StringComparison.OrdinalIgnoreCase));
                item.Dispose();
            }

            SetStatusMessage($"已删除 {result.deleted} 张，失败 {result.errors} 张。", AlbumSummaryText);
            AlbumEmptyText.IsVisible = _albumItems.Count == 0;
        }
        catch (Exception ex)
        {
            SecondaryLog.Warn("删除本机照片失败：" + ex.Message);
            SetStatusMessage("删除本机照片失败：" + ex.Message, AlbumSummaryText);
        }
    }

    private async void OnAlbumDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (AlbumList.SelectedItem is not AlbumItem item) return;
        try
        {
            var preview = new ImagePreviewWindow(item.Path, item.Name);
            await preview.ShowDialog(this);
        }
        catch (Exception ex)
        {
            SecondaryLog.Warn("打开本机照片预览失败：" + ex.Message);
            SetStatusMessage("打开预览失败：" + ex.Message, AlbumSummaryText);
        }
    }

    private void CloseAlbumPage()
    {
        if (_albumCts is { IsCancellationRequested: false })
            _albumCts.Cancel();
        _albumCts?.Dispose();
        _albumCts = null;
        DisposeAlbumItems();
        _albumFiles.Clear();
        _albumLoaded = 0;
        _albumLoading = false;
        AlbumEmptyText.IsVisible = true;
    }

    private void DisposeAlbumItems()
    {
        foreach (var item in _albumItems) item.Dispose();
        _albumItems.Clear();
    }

    private void SetStatusMessage(string text, TextBlock target)
    {
        target.Text = text;
        SecondaryLog.Info(text);
    }
}

public sealed class AlbumItem : INotifyPropertyChanged, IDisposable
{
    private Bitmap? _thumb;

    public AlbumItem(AlbumFile file)
    {
        Path = file.Path;
        Name = file.Name;
        Details = $"{file.AppId} · {FormatSize(file.Size)}";
    }

    public string Path { get; }
    public string Name { get; }
    public string Details { get; }

    public Bitmap? Thumb
    {
        get => _thumb;
        set
        {
            if (ReferenceEquals(_thumb, value)) return;
            _thumb = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumb)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Dispose()
    {
        _thumb?.Dispose();
        _thumb = null;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.0") + " KB";
        return (bytes / 1024.0 / 1024.0).ToString("0.0") + " MB";
    }
}
