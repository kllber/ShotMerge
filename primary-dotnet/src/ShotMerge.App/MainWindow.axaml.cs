using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ShotMerge.Core;
using ShotMerge.Server;

namespace ShotMerge.App;

public partial class MainWindow : Window
{
    private List<GalleryItem> _allItems = new();
    private readonly SemaphoreSlim _galleryLock = new(1, 1);
    private bool _galleryReloadPending;
    private string _sortMode = "all";
    private bool _organizeArmed;

    private GalleryItem? _currentGame;
    private GalleryItem? _renameItem;
    private readonly ObservableCollection<ScreenshotItem> _currentScreenshots = new();
    private CancellationTokenSource? _gameCts;
    private CancellationTokenSource? _coverCts;
    private int _viewerIndex = -1;
    private Bitmap? _viewerBitmap;
    private readonly HashSet<ScreenshotItem> _thumbRequested = new();
    private bool _thumbLoading;
    private bool _screenshotSortDescending = true;
    private bool _screenshotMultiSelect;
    private bool _transferRefreshQueued;
    private readonly DispatcherTimer _settingsSaveTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(650),
    };
    private bool _suppressSettingsAutoSave;
    private bool _settingsSaveRunning;
    private bool _settingsSavePending;
    private bool _restartPromptOpen;
    private bool _externalPromptShown;
    private bool _userDataBusy;
    private TutorialWindow? _tutorialWindow;

    private readonly DispatcherTimer _sidebarTimer = new()
    {
        Interval = TimeSpan.FromSeconds(20),
    };
    private readonly DispatcherTimer _autoRefreshTimer = new()
    {
        Interval = TimeSpan.FromSeconds(2),
    };
    private readonly DispatcherTimer _duplicateNoticeTimer = new()
    {
        Interval = TimeSpan.FromSeconds(1.5),
    };
    private int _pendingDuplicateCount;
    private string? _pendingDuplicateFolder;
    private bool _duplicateNoticeOpen;
    private bool _sidebarRefreshing;
    private readonly Dictionary<string, bool> _probeStatus =
        new(StringComparer.OrdinalIgnoreCase);
    private DateTime _probeAtUtc = DateTime.MinValue;
    private bool _deviceProbeRunning;
    private bool _startupDuplicateScanStarted;
    private DateTime _lastScreenshotLayoutCheckUtc = DateTime.MinValue;

    private const int ThumbBatchSize = 80;

    public MainWindow()
    {
        AvaloniaXamlLoader.Load(this);
        Icon = AppIcons.Window;

        // 整个生命周期只绑定这一个集合；切换相册只清空/添加，
        // 不反复替换 ItemsSource，避免旧条目残留导致串相册。
        if (this.FindControl<ItemsControl>("ScreenshotItems") is { } list)
            list.ItemsSource = _currentScreenshots;

        HostAutoOrganizer.Organized += OnAutoOrganized;
        TransferCenter.Changed += OnTransferChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;

        _sidebarTimer.Tick += (_, _) =>
        {
            if (IsVisible && WindowState != WindowState.Minimized)
                _ = RefreshSidebarAsync();
        };

        _autoRefreshTimer.Tick += (_, _) =>
        {
            _autoRefreshTimer.Stop();
            if (C<Grid>("GalleryView")?.IsVisible == true)
                _ = LoadGalleryAsync();
        };

        _duplicateNoticeTimer.Tick += async (_, _) =>
        {
            _duplicateNoticeTimer.Stop();
            if (_pendingDuplicateCount <= 0 || _duplicateNoticeOpen) return;

            var count = _pendingDuplicateCount;
            var folder = _pendingDuplicateFolder;
            _pendingDuplicateCount = 0;
            _pendingDuplicateFolder = null;
            _duplicateNoticeOpen = true;
            try
            {
                var message =
                    $"已发现 {count} 张同名的压缩重复截图。\n\n" +
                    "已保留体积更大的未压缩副本，并把较小文件移到桌面：" +
                    (folder ?? "桌面上的 ShotMerge_重复压缩截图 文件夹") +
                    "\n\n原文件没有被删除，请检查确认后自行删除。";
                SetText("StatusText", $"发现 {count} 张压缩重复截图，已移到桌面。");
                var dialog = new SimpleDialogWindow(
                    "发现压缩重复截图", message, "知道了");
                await dialog.ShowDialog<bool>(this);
            }
            finally
            {
                _duplicateNoticeOpen = false;
                if (_pendingDuplicateCount > 0)
                    _duplicateNoticeTimer.Start();
            }
        };

        DuplicateScreenshotCleaner.Cleaned += OnDuplicatesCleaned;

        _settingsSaveTimer.Tick += async (_, _) =>
        {
            _settingsSaveTimer.Stop();
            await ApplySettingsFromFormAsync();
        };

        // 只在窗口可见时刷新侧边栏；隐藏到托盘后完全停止，避免后台枚举进程。
        PropertyChanged += (_, e) =>
        {
            if (e.Property != IsVisibleProperty) return;
            if (IsVisible)
            {
                _sidebarTimer.Start();
                _ = RefreshSidebarAsync();
            }
            else
            {
                _sidebarTimer.Stop();
            }
        };
    }

    private void OnAutoOrganized()
    {
        // 自动整理会按 App 连续触发很多次；不要每个 App 都重扫整个相册。
        // 用 2 秒静默窗口合并成一次刷新。
        Dispatcher.UIThread.Post(() =>
        {
            if (C<Grid>("GalleryView")?.IsVisible != true) return;
            _autoRefreshTimer.Stop();
            _autoRefreshTimer.Start();
        });
    }

    private void OnDuplicatesCleaned(DuplicateCleanupResult result)
    {
        if (result.Moved <= 0) return;

        Dispatcher.UIThread.Post(() =>
        {
            _pendingDuplicateCount += result.Moved;
            _pendingDuplicateFolder = result.DestinationRoot ?? _pendingDuplicateFolder;
            _duplicateNoticeTimer.Stop();
            _duplicateNoticeTimer.Start();

            if (C<Grid>("GalleryView")?.IsVisible == true)
            {
                _autoRefreshTimer.Stop();
                _autoRefreshTimer.Start();
            }
        });
    }

    protected override void OnClosed(EventArgs e)
    {
        CloseTutorialWindow();
        HostAutoOrganizer.Organized -= OnAutoOrganized;
        TransferCenter.Changed -= OnTransferChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        _sidebarTimer.Stop();
        _autoRefreshTimer.Stop();
        _duplicateNoticeTimer.Stop();
        DuplicateScreenshotCleaner.Cleaned -= OnDuplicatesCleaned;
        _coverCts?.Cancel();
        _gameCts?.Cancel();
        base.OnClosed(e);
    }

    private void CloseTutorialWindow()
    {
        var tutorial = _tutorialWindow;
        _tutorialWindow = null;
        if (tutorial is null) return;
        try { tutorial.Close(); } catch { }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        // 每次从托盘打开都刷新一次，避免看到过期数据。
        _ = LoadGalleryAsync();
        _sidebarTimer.Start();
        _ = RefreshSidebarAsync();
        MaybeShowTutorial();

        // 只在窗口打开后扫描一次旧库存；新导入的转换图仍由整理事件按 App 清理。
        if (!_startupDuplicateScanStarted)
        {
            _startupDuplicateScanStarted = true;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5));
                    var cleanup = await DuplicateScreenshotCleaner.CleanAllAsync(
                        Path.GetFullPath(AppConfig.ScreenshotRoot));
                    if (cleanup.Moved > 0 || cleanup.Failed > 0)
                        AppLog.Info(
                            $"启动时压缩重复截图清理：移动 {cleanup.Moved}，失败 {cleanup.Failed}，目录 {cleanup.DestinationRoot ?? "-"}");
                }
                catch (Exception ex)
                {
                    AppLog.Warn("启动时压缩重复截图清理失败：" + ex.Message);
                }
            });
        }
    }

    private T? C<T>(string name) where T : Control => this.FindControl<T>(name);

    private void SetText(string name, string text)
    {
        var block = C<TextBlock>(name);
        if (block is not null) block.Text = text;
    }

    private void SetActive(string name, bool active)
    {
        var button = C<Button>(name);
        if (button is null) return;
        if (active)
        {
            if (!button.Classes.Contains("active")) button.Classes.Add("active");
        }
        else
        {
            button.Classes.Remove("active");
        }
    }

    // ---------- 导航 ----------

    private void OnNavGallery(object? sender, RoutedEventArgs e)
    {
        ShowView("gallery");
        _ = LoadGalleryAsync();
    }
    private void OnNavTransfer(object? sender, RoutedEventArgs e) => ShowView("transfer");
    private void OnNavDevices(object? sender, RoutedEventArgs e) => ShowView("devices");
    private void OnNavTools(object? sender, RoutedEventArgs e) => ShowView("tools");
    private void OnNavSettings(object? sender, RoutedEventArgs e) => ShowView("settings");

    private void ShowView(string view)
    {
        if (C<Grid>("GalleryView") is { } gallery) gallery.IsVisible = view == "gallery";
        if (C<ScrollViewer>("SettingsView") is { } settings) settings.IsVisible = view == "settings";
        if (C<Grid>("ToolsView") is { } tools) tools.IsVisible = view == "tools";
        if (C<Grid>("DevicesView") is { } devices) devices.IsVisible = view == "devices";
        if (C<Grid>("TransferView") is { } transfer) transfer.IsVisible = view == "transfer";
        if (C<StackPanel>("GalleryActions") is { } actions) actions.IsVisible = view == "gallery";

        if (C<TextBlock>("PageTitle") is { } title)
            title.Text = view switch
            {
                "settings" => "设置",
                "tools" => "工具",
                "devices" => "连接",
                "transfer" => "传输",
                _ => "相册",
            };

        if (C<TextBlock>("PageSubtitle") is { } subtitle)
            subtitle.Text = view switch
            {
                "settings" => "截图目录、自动整理、游戏名识别、用户数据备份",
                "tools" => "独立转换工具 · 不在主程序内运行",
                "devices" => "当前电脑是主要机器 · 管理已连接的次要机器",
                "transfer" => "查看次要机上传与本机整理进度",
                _ => "按游戏与时间浏览所有截图",
            };

        SetActive("NavGallery", view == "gallery");
        SetActive("NavTransfer", view == "transfer");
        SetActive("NavDevices", view == "devices");
        SetActive("NavTools", view == "tools");
        SetActive("NavSettings", view == "settings");

        if (view == "settings")
        {
            LoadSettingsIntoForm();
            RefreshCacheStats();
        }

        if (view == "tools")
            RefreshToolStatus();

        if (view == "devices")
        {
            LoadSettingsIntoForm();
            LoadDevices();
        }

        if (view == "transfer") RefreshTransfers();
    }

    // ---------- 筛选 ----------

    private void OnSearchChanged(object? sender, TextChangedEventArgs e) => ApplyFilter();

    private void OnFilterAll(object? sender, RoutedEventArgs e) => SetSortMode("all");
    private void OnFilterGame(object? sender, RoutedEventArgs e) => SetSortMode("game");
    private void OnFilterTime(object? sender, RoutedEventArgs e) => SetSortMode("time");
    private void OnFilterSource(object? sender, RoutedEventArgs e) => SetSortMode("source");

    private void SetSortMode(string mode)
    {
        _sortMode = mode;
        SetActive("ChipAll", mode == "all");
        SetActive("ChipGame", mode == "game");
        SetActive("ChipTime", mode == "time");
        SetActive("ChipSource", mode == "source");
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var search = C<TextBox>("SearchBox")?.Text?.Trim() ?? "";

        IEnumerable<GalleryItem> query = _allItems;
        if (search.Length > 0)
        {
            query = query.Where(i =>
                i.Title.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                i.AppId.ToString().Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        query = _sortMode switch
        {
            "game" => query.OrderBy(i => i.Title, StringComparer.CurrentCulture),
            "source" => query.OrderBy(i => i.Source, StringComparer.CurrentCulture)
                             .ThenByDescending(i => i.Latest),
            _ => query.OrderByDescending(i => i.Latest),
        };

        var items = query.ToList();
        if (C<ItemsControl>("GalleryItems") is { } list) list.ItemsSource = items;
        Dispatcher.UIThread.Post(UpdateGalleryColumns);

        if (C<TextBlock>("SummaryText") is { } summary)
            summary.Text = $"{items.Count} 个游戏 · {items.Sum(i => i.Count)} 张";
    }

    // ---------- 连接 / 传输 / 教程 ----------

    private void OnNetworkAddressChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(RefreshLocalIp);

    private void RefreshLocalIp()
    {
        var ip = NetworkInfo.GetLanIPv4();
        SetText("LocalIpText",
            string.IsNullOrWhiteSpace(ip)
                ? "未检测到局域网 IPv4，请检查网络连接。"
                : $"当前设备 IP：{ip}（次要机填写这个地址）");
    }

    private void LoadDevices()
    {
        try
        {
            RefreshLocalIp();
            var registry = DeviceRegistry.Load(Path.GetFullPath(AppConfig.WorkRoot));
            var records = registry.Snapshot();
            var items = new List<ConnectionDevice>();

            var probedRecently = _probeAtUtc != DateTime.MinValue &&
                                 DateTime.UtcNow - _probeAtUtc < TimeSpan.FromMinutes(2);
            var onlineCount = records.Count(d => IsDeviceOnline(d, probedRecently));
            SetText("SidebarDeviceText", $"次要机 {records.Count} · 在线 {onlineCount}");

            foreach (var device in records)
            {
                var probed = probedRecently &&
                             _probeStatus.TryGetValue(device.DeviceName, out _);
                var online = IsDeviceOnline(device, probedRecently);
                items.Add(new ConnectionDevice
                {
                    Name = device.DeviceName,
                    Detail = $"{device.LastIp} · 已接收 {device.TotalFiles} 张 · {RelativeTime(device.LastSeenUtc)}",
                    Status = probed
                        ? (online ? "在线" : "离线")
                        : (online ? "在线" : "最近在线"),
                    StatusBrush = new SolidColorBrush(Color.Parse(online ? "#3DDC84" : "#6F7A8C")),
                });
            }

            if (C<ItemsControl>("DevicesItems") is { } list) list.ItemsSource = items;
            if (C<TextBlock>("NoDevicesHint") is { } hint) hint.IsVisible = items.Count == 0;

            SetText("MainDeviceSummary",
                $"设备名称：{AppConfig.DeviceName} · 端口 {AppConfig.Port} · " +
                $"局域网：{(AppConfig.ListenAddress == "0.0.0.0" ? "已开启" : "仅本机")}");
        }
        catch (Exception ex)
        {
            SetText("ConnectionStatus", "读取设备失败：" + ex.Message);
        }
    }

    private void OnRefreshDevices(object? sender, RoutedEventArgs e) =>
        _ = RefreshDevicesAsync();

    private bool IsDeviceOnline(DeviceRecord device, bool probedRecently)
    {
        if (probedRecently && _probeStatus.TryGetValue(device.DeviceName, out var online))
            return online;
        return DateTime.UtcNow - device.LastSeenUtc < TimeSpan.FromMinutes(5);
    }

    private async Task RefreshDevicesAsync()
    {
        if (_deviceProbeRunning) return;
        _deviceProbeRunning = true;
        try
        {
            var records = DeviceRegistry.Load(Path.GetFullPath(AppConfig.WorkRoot)).Snapshot();
            if (records.Count == 0)
            {
                LoadDevices();
                SetText("ConnectionStatus", "还没有连接过次要机。");
                return;
            }

            SetText("ConnectionStatus", "正在向已连接次要机发送查询…");
            var online = await DevicePingService.QueryAsync(
                records, AppConfig.Token, CancellationToken.None);

            _probeStatus.Clear();
            foreach (var device in records)
                _probeStatus[device.DeviceName] = online.Contains(device.DeviceName);
            _probeAtUtc = DateTime.UtcNow;

            LoadDevices();
            var onlineCount = records.Count(d => online.Contains(d.DeviceName));
            SetText("ConnectionStatus",
                $"查询完成：在线 {onlineCount}，离线 {records.Count - onlineCount}。");
        }
        catch (Exception ex)
        {
            SetText("ConnectionStatus", "查询次要机失败：" + ex.Message);
            AppLog.Warn("查询次要机在线状态失败：" + ex.Message);
        }
        finally
        {
            _deviceProbeRunning = false;
        }
    }

    private void RefreshTransfers()
    {
        var records = TransferCenter.Snapshot();

        var active = records
            .Where(r => r.State is TransferState.Waiting or TransferState.Running)
            .ToList();

        var done = records
            .Where(r => r.State is TransferState.Completed or TransferState.Failed)
            .OrderByDescending(r => r.UpdatedUtc)
            .Take(50)
            .ToList();

        if (C<ItemsControl>("TransferActiveItems") is { } activeList)
            activeList.ItemsSource = active.Select(MapTransfer).ToList();

        if (C<ItemsControl>("TransferDoneItems") is { } doneList)
            doneList.ItemsSource = done.Select(MapTransfer).ToList();

        if (C<TextBlock>("TransferActiveEmpty") is { } activeEmpty)
            activeEmpty.IsVisible = active.Count == 0;

        if (C<TextBlock>("TransferDoneEmpty") is { } doneEmpty)
            doneEmpty.IsVisible = done.Count == 0;

        SetText("TransferActiveSummary", active.Count == 0 ? "空闲" : $"{active.Count} 项");
    }

    private static TransferItem MapTransfer(TransferRecord record)
    {
        var (text, color) = record.State switch
        {
            TransferState.Waiting => ("等待中", "#D9A05B"),
            TransferState.Running => ("进行中", "#4C8DFF"),
            TransferState.Completed => ("已完成", "#3DDC84"),
            _ => ("失败", "#FF6B6B"),
        };

        return new TransferItem
        {
            Title = record.Title,
            Detail = record.Detail,
            Device = record.Device,
            StatusText = text,
            Progress = record.Progress,
            TimeText = RelativeTime(record.UpdatedUtc),
            StatusBrush = new SolidColorBrush(Color.Parse(color)),
        };
    }

    private static string RelativeTime(DateTime utc)
    {
        var delta = DateTime.UtcNow - utc;
        if (delta < TimeSpan.FromMinutes(1)) return "刚刚";
        if (delta < TimeSpan.FromHours(1)) return $"{(int)delta.TotalMinutes} 分钟前";
        if (delta < TimeSpan.FromDays(1)) return $"{(int)delta.TotalHours} 小时前";
        return $"{(int)delta.TotalDays} 天前";
    }

    private void OnTransferChanged()
    {
        if (_transferRefreshQueued) return;
        _transferRefreshQueued = true;

        Dispatcher.UIThread.Post(() =>
        {
            _transferRefreshQueued = false;
            if (C<Grid>("TransferView")?.IsVisible == true)
                RefreshTransfers();
        });
    }

    private void OnClearTransfers(object? sender, RoutedEventArgs e)
    {
        TransferCenter.ClearCompleted();
        RefreshTransfers();
    }

    private void MaybeShowTutorial()
    {
        if (Environment.GetEnvironmentVariable("SHOTMERGE_TEST_NO_TUTORIAL") == "1") return;
        if (AppConfig.TutorialShown) return;
        ShowTutorialWindow();
    }

    private void OnShowTutorial(object? sender, RoutedEventArgs e) => ShowTutorialWindow();

    private void ShowTutorialWindow()
    {
        try
        {
            // 教程是非模态窗口：打开后主界面仍可操作，方便边看边做。
            if (_tutorialWindow is { IsVisible: true } existing)
            {
                existing.Activate();
                return;
            }

            var tutorial = new TutorialWindow();
            _tutorialWindow = tutorial;
            tutorial.Closed += (_, _) =>
            {
                if (ReferenceEquals(_tutorialWindow, tutorial))
                    _tutorialWindow = null;
            };
            tutorial.Show(this);
        }
        catch (Exception ex)
        {
            AppLog.Warn("打开教程失败：" + ex.Message);
        }
    }

    // ---------- 响应式布局 / 侧边栏 / 日期排序 ----------

    private void OnGalleryItemsSizeChanged(object? sender, SizeChangedEventArgs e) =>
        UpdateGalleryColumns();

    private void OnScreenshotItemsSizeChanged(object? sender, SizeChangedEventArgs e) =>
        UpdateScreenshotColumns();

    private void UpdateGalleryColumns()
    {
        if (C<ItemsControl>("GalleryItems") is not { } list) return;
        if (list.ItemsPanelRoot is not UniformGrid grid) return;

        var width = list.Bounds.Width;
        if (width <= 0) return;

        // 卡片最小宽度约 240（含间距）；窗口越宽列数越多，避免右侧大片空白。
        var columns = Math.Clamp((int)((width + 14) / (240 + 14)), 1, 8);
        if (grid.Columns != columns) grid.Columns = columns;
    }

    private void UpdateScreenshotColumns()
    {
        if (C<ItemsControl>("ScreenshotItems") is not { } list) return;
        if (list.ItemsPanelRoot is not UniformGrid grid) return;

        var width = list.Bounds.Width;
        if (width <= 0) return;

        // 截图卡片最小宽度约 200（含间距）。
        var columns = Math.Clamp((int)((width + 14) / (200 + 14)), 1, 10);
        if (grid.Columns != columns) grid.Columns = columns;
    }

    private async Task RefreshSidebarAsync()
    {
        if (_sidebarRefreshing) return;
        _sidebarRefreshing = true;

        try
        {
            var running = await Task.Run(() => SteamGameLibrary.GetRunningGames());
            var devices = await Task.Run(() =>
                DeviceRegistry.Load(Path.GetFullPath(AppConfig.WorkRoot)).Snapshot());

            if (!IsVisible || WindowState == WindowState.Minimized) return;

            var gameText = running.Count switch
            {
                0 => "未检测到运行中的 Steam 游戏",
                1 => running[0].Name,
                _ => $"{running[0].Name} · 等 {running.Count} 款",
            };
            SetText("SidebarGameText", gameText);

            var online = devices.Count(d =>
                DateTime.UtcNow - d.LastSeenUtc < TimeSpan.FromMinutes(5));
            SetText("SidebarDeviceText", $"次要机 {devices.Count} · 在线 {online}");
        }
        catch
        {
            if (IsVisible) SetText("SidebarGameText", "状态读取失败");
        }
        finally
        {
            _sidebarRefreshing = false;
        }
    }

    private void OnToggleScreenshotSort(object? sender, RoutedEventArgs e)
    {
        _screenshotSortDescending = !_screenshotSortDescending;
        ApplyScreenshotSort();

        // 只重排已有条目，不重新解码缩略图，也不会混入其他相册。
        if (C<ScrollViewer>("ScreenshotScroll") is { } scroll)
            scroll.Offset = default;

        if (_currentGame is not null)
            UpdateThumbProgress(_currentGame);
    }

    private void ApplyScreenshotSort()
    {
        var ordered = _screenshotSortDescending
            ? _currentScreenshots
                .OrderByDescending(s => s.Time == default ? DateTime.MinValue : s.Time)
                .ToList()
            : _currentScreenshots
                .OrderBy(s => s.Time == default ? DateTime.MaxValue : s.Time)
                .ToList();

        _currentScreenshots.Clear();
        foreach (var item in ordered)
            _currentScreenshots.Add(item);

        if (C<Button>("ScreenshotSortButton") is { } button)
        {
            button.Content = _screenshotSortDescending
                ? "日期 ↓ 最新"
                : "日期 ↑ 最早";
        }
    }

    // ---------- 相册 ----------

    private async void OnRefreshClick(object? sender, RoutedEventArgs e) =>
        await LoadGalleryAsync();

    private async Task LoadGalleryAsync()
    {
        // 避免“打开窗口”和“点刷新”同时加载，导致列表重复/错乱；
        // 但如果加载期间又触发了刷新，必须记下来，完成后再加载一次，不能丢掉。
        if (!await _galleryLock.WaitAsync(0))
        {
            _galleryReloadPending = true;
            return;
        }

        _coverCts?.Cancel();
        _coverCts?.Dispose();
        _coverCts = new CancellationTokenSource();

        try
        {
            SetText("StatusText", "正在读取截图…");

            var root = Path.GetFullPath(AppConfig.ScreenshotRoot);
            var work = Path.GetFullPath(AppConfig.WorkRoot);

            // AppID 7 是 Steam 系统界面截图；刷新时把旧的任意 *_7 名字归一化。
            try
            {
                await ArchiveStore.ArchiveLock.WaitAsync();
                try { new ArchiveStore(root).EnsureSpecialFolderName(Naming.SteamShellAppId); }
                finally { ArchiveStore.ArchiveLock.Release(); }
            }
            catch { /* 重命名失败不阻断相册 */ }

            var groups = GalleryScanner.Scan(root);
            var sources = SourceRegistry.Load(work, root);

            // 游戏文件夹被删除后，自动清理它的自定义封面；缩略图缓存清理不会走这里。
            CoverStore.CleanupOrphans(root, groups.Select(g => g.AppId).ToList());

            var items = new List<GalleryItem>();

            foreach (var group in groups)
            {
                var coverPath = group.CoverPath;
                var device = coverPath is null
                    ? AppConfig.DeviceName
                    : sources.Get(coverPath) ?? AppConfig.DeviceName;

                items.Add(new GalleryItem
                {
                    AppId = group.AppId,
                    Title = group.GameName,
                    Subtitle = $"{group.AppId} · {group.Count} 张 · 来自 {device}",
                    Source = device,
                    Count = group.Count,
                    Latest = group.Latest,
                    FolderPath = group.FolderPath,
                    CoverPath = coverPath,
                    CustomCoverPath = CoverStore.Find(group.AppId),
                    Files = group.Files,
                });
            }

            var uncounted = CountUncountedImages(root);
            var unsupportedHdr = CountUnsupportedHdrImages(root);
            AppLog.Info(
                $"相册统计: 显示 {items.Sum(i => i.Count)} 张 / {items.Count} 个游戏; " +
                $"根目录/_重复/_冲突 未计入 {uncounted} 张; " +
                $"其他 HDR（JXR/JXL/EXR/HDR）未计入 {unsupportedHdr} 张; root={root}");

            // 先替换列表并显示卡片，封面在后台加载。
            var previous = _allItems;
            _allItems = items;
            ApplyFilter();

            foreach (var old in previous)
                DisposeLater(old.Cover);

            var unknown = items.Count(i => i.Title == Naming.UnknownGamePrefix);
            var hints = new List<string>();
            if (unknown > 0) hints.Add($"{unknown} 个游戏名未查询到");
            if (uncounted > 0)
                hints.Add($"{uncounted} 张在根目录/_重复/_冲突（未计入）");
            if (unsupportedHdr > 0)
                hints.Add($"{unsupportedHdr} 张 JXR/JXL/EXR/HDR 未计入（暂不支持预览）");
            var hint = hints.Count > 0 ? " · " + string.Join(" · ", hints) : "";
            var configured = !string.IsNullOrWhiteSpace(AppConfig.Settings.ScreenshotRoot);

            SetText("StatusText", !configured
                ? "还没有设置截图目录，请到“设置”里选择。"
                : items.Count == 0
                    ? $"还没有截图 · 目录：{root}"
                    : $"就绪 · 目录：{root}{hint} · 关闭窗口会最小化到托盘");

            _ = LoadCoversAsync(items, _coverCts.Token);
        }
        catch (Exception ex)
        {
            SetText("StatusText", "读取失败：" + ex.Message);
        }
        finally
        {
            _galleryLock.Release();
            if (_galleryReloadPending)
            {
                _galleryReloadPending = false;
                _ = LoadGalleryAsync();
            }
        }
    }

    private static int CountUnsupportedHdrImages(string root)
    {
        if (!Directory.Exists(root)) return 0;

        var count = 0;

        static int Count(string dir)
        {
            try
            {
                return Directory
                    .EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly)
                    .Count(GalleryScanner.IsUnsupportedHdrImage);
            }
            catch
            {
                return 0;
            }
        }

        count += Count(root);

        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(dir);
            if (!Naming.TryParseAppId(name, out _)) continue;
            count += Count(dir);
        }

        return count;
    }

    private static int CountUncountedImages(string root)
    {
        static int Count(string dir, bool recursive)
        {
            if (!Directory.Exists(dir)) return 0;
            try
            {
                return Directory
                    .EnumerateFiles(dir, "*", recursive
                        ? SearchOption.AllDirectories
                        : SearchOption.TopDirectoryOnly)
                    .Count(GalleryScanner.IsSupportedImage);
            }
            catch
            {
                return 0;
            }
        }

        // 只做很轻的统计：根目录第一层 + 两个已知隔离目录。
        // 不做全库递归，避免 OneDrive 大目录拖慢相册。
        return Count(root, recursive: false)
             + Count(Path.Combine(root, "_重复"), recursive: true)
             + Count(Path.Combine(root, "_冲突"), recursive: true);
    }

    private async Task LoadCoversAsync(List<GalleryItem> items, CancellationToken ct)
    {
        try
        {
            await Parallel.ForEachAsync(
                items,
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (item, token) =>
                {
                    var coverSource = item.CustomCoverPath ?? item.CoverPath;
                    if (coverSource is null) return;

                    Bitmap? cover;
                    try
                    {
                        cover = await Task.Run(() => LoadThumbnail(coverSource, 480), token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch
                    {
                        return;
                    }

                    if (token.IsCancellationRequested)
                    {
                        DisposeLater(cover);
                        return;
                    }

                    Dispatcher.UIThread.Post(() =>
                    {
                        if (token.IsCancellationRequested)
                        {
                            DisposeLater(cover);
                            return;
                        }
                        item.Cover = cover;
                    });
                });
        }
        catch (OperationCanceledException) { }
        catch { /* 封面加载失败不影响卡片显示 */ }
    }

    // ---------- 整理（二次确认） ----------

    private async void OnOrganizeClick(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(AppConfig.Settings.ScreenshotRoot))
        {
            SetText("StatusText", "请先在“设置”里选择截图目录。");
            return;
        }

        var button = C<Button>("OrganizeButton");

        if (!_organizeArmed)
        {
            _organizeArmed = true;
            if (button is not null) button.Content = "再次点击确认整理";
            await Task.Delay(4000);
            if (_organizeArmed)
            {
                _organizeArmed = false;
                if (button is not null) button.Content = "整理历史截图";
            }
            return;
        }

        _organizeArmed = false;
        if (button is not null)
        {
            button.Content = "整理历史截图";
            button.IsEnabled = false;
        }

        try
        {
            SetText("StatusText", "正在整理历史截图…（先移动文件，随后联网补全游戏名）");

            var processed = 0;
            var renamed = 0;
            var progress = new Progress<OrganizeItem>(item =>
            {
                processed++;

                if (item.Action == OrganizeAction.Failed)
                {
                    AppLog.Error(
                        $"整理失败: {item.Source} -> {item.Destination ?? "-"} ({item.Reason})");
                }

                if (item.Action == OrganizeAction.Renamed)
                {
                    renamed++;
                    SetText("StatusText", $"正在补全游戏名… 已重命名 {renamed} 个文件夹");
                    return;
                }

                if (processed % 20 == 0 ||
                    item.Action is OrganizeAction.Moved or OrganizeAction.Conflict or OrganizeAction.Failed)
                {
                    SetText("StatusText", $"正在整理… 已处理 {processed} 个文件");
                }
            });

            var summary = await Bootstrap.OrganizeAsync(false, progress, CancellationToken.None);
            await LoadGalleryAsync();

            var unknown = _allItems.Count(i => i.Title == Naming.UnknownGamePrefix);
            var hints = new List<string>();

            if (summary.Failed > 0)
                hints.Add($"失败 {summary.Failed}，详见 logs/app.log");
            if (unknown > 0)
                hints.Add($"{unknown} 个游戏名未查询到；可联网后再次整理，或右键重命名");

            var hintText = hints.Count > 0 ? "（" + string.Join("；", hints) + "）" : "";
            SetText("StatusText",
                $"整理完成：移动 {summary.Moved}，重命名 {summary.Renamed}，重复 {summary.Duplicates}，" +
                $"冲突 {summary.Conflicts}，跳过 {summary.Skipped}，失败 {summary.Failed}{hintText}");
        }
        catch (Exception ex)
        {
            SetText("StatusText", "整理失败：" + ex.Message);
        }
        finally
        {
            if (button is not null) button.IsEnabled = true;
        }
    }

    // ---------- 设置 ----------

    private void OnSettingsTextChanged(object? sender, TextChangedEventArgs e) =>
        ScheduleSettingsAutoSave();

    private void OnSettingsToggleChanged(object? sender, RoutedEventArgs e) =>
        ScheduleSettingsAutoSave();

    private void ScheduleSettingsAutoSave()
    {
        if (_suppressSettingsAutoSave) return;
        _settingsSaveTimer.Stop();
        _settingsSaveTimer.Start();
    }

    private void LoadSettingsIntoForm()
    {
        _suppressSettingsAutoSave = true;
        try
        {
            var settings = AppConfig.Settings;

            if (C<TextBox>("RootPathBox") is { } root)
            {
                root.Text = string.IsNullOrWhiteSpace(settings.ScreenshotRoot)
                    ? ""
                    : PathUtil.Resolve(AppConfig.DataRoot, settings.ScreenshotRoot);
            }
            if (C<TextBox>("DeviceNameBox") is { } device)
                device.Text = settings.DeviceName ?? Environment.MachineName;
            if (C<TextBox>("PortBox") is { } port) port.Text = (settings.Port ?? 8765).ToString();
            if (C<CheckBox>("LanAccessCheck") is { } lan)
                lan.IsChecked = string.Equals(settings.ListenAddress, "0.0.0.0", StringComparison.Ordinal);
            if (C<TextBox>("TokenBox") is { } token) token.Text = settings.Token ?? "sm2026";
            if (C<TextBox>("GameLangBox") is { } lang) lang.Text = settings.GameNameLanguage ?? "schinese";
            if (C<CheckBox>("AutoOrganizeCheck") is { } auto)
                auto.IsChecked = settings.AutoOrganize ?? true;
            if (C<CheckBox>("AutoStartCheck") is { } autoStart)
            {
                autoStart.IsChecked = settings.AutoStart ?? true;
                autoStart.IsEnabled = AutoStartService.IsSupported && !AppConfig.IsDevelopment;
            }
            if (C<CheckBox>("ConfirmExternalCheck") is { } confirm)
                confirm.IsChecked = settings.AllowExternalRoot;
        }
        finally
        {
            _suppressSettingsAutoSave = false;
        }

        SetText("SettingsStatus", "修改后自动保存，无需手动点击保存。");
    }

    private void OnRefreshCacheStats(object? sender, RoutedEventArgs e) =>
        RefreshCacheStats();

    private void RefreshCacheStats()
    {
        try
        {
            var data = Path.Combine(AppConfig.DataRoot, "data");
            var thumbs = GetDirectoryStats(Path.Combine(data, "thumbs"));
            var work = GetDirectoryStats(Path.Combine(data, "work"));
            var keys = GetDirectoryStats(Path.Combine(data, "keys"));
            var logs = GetDirectoryStats(Path.Combine(AppConfig.DataRoot, "logs"));
            var covers = CoverStore.GetStats();

            var gameNamePath = Path.Combine(
                AppConfig.DataRoot, "config", "game-names.json");
            var gameNameSize = File.Exists(gameNamePath)
                ? new FileInfo(gameNamePath).Length
                : 0;

            SetText("ThumbCacheInfo",
                $"缩略图缓存（可清理）：{FormatBytes(thumbs.Bytes)} · {thumbs.Count} 个文件");
            SetText("GameNameCacheInfo",
                $"游戏名缓存（可清理）：{FormatBytes(gameNameSize)}");
            SetText("CoverCacheInfo",
                $"自定义封面（用户数据，不随缓存清理删除）：{covers.Count} 张 · {FormatBytes(covers.Bytes)}");
            SetText("RuntimeCacheInfo",
                $"运行数据（索引/来源/设备/密钥，不可清理）：{FormatBytes(work.Bytes + keys.Bytes)}");
            SetText("LogCacheInfo",
                $"日志（可自行清理，不影响功能）：{FormatBytes(logs.Bytes)} · {logs.Count} 个文件");
        }
        catch (Exception ex)
        {
            SetText("CacheStatus", "统计缓存失败：" + ex.Message);
        }
    }

    private void SetUserDataButtonsEnabled(bool enabled)
    {
        if (C<Button>("ExportUserDataButton") is { } export) export.IsEnabled = enabled;
        if (C<Button>("ImportUserDataButton") is { } import) import.IsEnabled = enabled;
    }

    private async void OnExportUserData(object? sender, RoutedEventArgs e)
    {
        if (_userDataBusy) return;
        _userDataBusy = true;
        SetUserDataButtonsEnabled(false);
        try
        {
            var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage is null)
            {
                SetText("UserDataStatus", "导出失败：当前环境不支持文件选择。");
                return;
            }

            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出用户数据",
                SuggestedFileName = UserDataBackup.ArchiveName,
                DefaultExtension = null,
                ShowOverwritePrompt = false,
                FileTypeChoices = new[]
                {
                    new FilePickerFileType(UserDataBackup.ArchiveName)
                    {
                        Patterns = new[] { UserDataBackup.ArchiveName },
                    },
                    FilePickerFileTypes.All,
                },
            });
            if (file is null) return;

            var selected = file.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(selected))
            {
                SetText("UserDataStatus", "导出失败：无法获取保存路径。");
                return;
            }

            var directory = Path.GetDirectoryName(selected);
            if (string.IsNullOrWhiteSpace(directory))
            {
                SetText("UserDataStatus", "导出失败：保存目录无效。");
                return;
            }

            // 文件名固定为“SM用户数据”，用户只需要选择目录。
            var target = Path.Combine(directory, UserDataBackup.ArchiveName);
            if (File.Exists(target))
            {
                var overwrite = new SimpleDialogWindow(
                    "覆盖用户数据备份",
                    $"目录中已经存在“{UserDataBackup.ArchiveName}”。\n\n覆盖后旧备份文件不可恢复，确定继续？",
                    "覆盖",
                    "取消");
                if (!await overwrite.ShowDialog<bool>(this)) return;
            }

            SetText("UserDataStatus", "正在导出用户数据…");
            await UserDataBackup.ExportAsync(target, CancellationToken.None);
            SetText("UserDataStatus", $"导出成功：{target}");
            SetText("SettingsStatus", $"用户数据已导出：{target}");
        }
        catch (Exception ex)
        {
            SetText("UserDataStatus", "导出失败：" + ex.Message);
            AppLog.Error("导出用户数据失败", ex);
        }
        finally
        {
            _userDataBusy = false;
            SetUserDataButtonsEnabled(true);
        }
    }

    private async void OnImportUserData(object? sender, RoutedEventArgs e)
    {
        if (_userDataBusy) return;
        if (_settingsSaveRunning)
        {
            SetText("UserDataStatus", "设置正在保存，请稍后再导入。");
            return;
        }

        _userDataBusy = true;
        SetUserDataButtonsEnabled(false);
        try
        {
            var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage is null)
            {
                SetText("UserDataStatus", "导入失败：当前环境不支持文件选择。");
                return;
            }

            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入用户数据",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType(UserDataBackup.ArchiveName)
                    {
                        Patterns = new[] { UserDataBackup.ArchiveName },
                    },
                    FilePickerFileTypes.All,
                },
            });
            if (files.Count == 0) return;

            var archivePath = files[0].TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(archivePath))
            {
                SetText("UserDataStatus", "导入失败：无法读取所选文件路径。");
                return;
            }

            var confirm = new SimpleDialogWindow(
                "覆盖导入用户数据",
                "导入会直接覆盖当前版本的全部用户数据，包括设置、自定义封面、“永不上传”排除记录、索引、来源设备和已连接设备记录。\n\n" +
                "旧数据不会与备份合并，导入后以备份文件为准。建议先导出当前数据。\n\n确定继续？",
                "覆盖并导入",
                "取消");
            if (!await confirm.ShowDialog<bool>(this)) return;

            _settingsSaveTimer.Stop();
            _settingsSavePending = false;
            CloseViewer();
            OnGameBack(null, new RoutedEventArgs());

            SetText("UserDataStatus", "正在校验并导入用户数据…");
            UserDataImportResult result;
            await _galleryLock.WaitAsync();
            try
            {
                await ServerRuntime.StopAsync();
                result = await UserDataBackup.ImportAsync(archivePath, CancellationToken.None);
            }
            catch (Exception ex)
            {
                result = new UserDataImportResult(false, "导入失败：" + ex.Message);
            }
            finally
            {
                AppConfig.ReloadSettings();
                ServerRuntime.Start();
                _galleryLock.Release();
            }

            LoadSettingsIntoForm();
            LoadDevices();
            RefreshCacheStats();
            _ = RefreshSidebarAsync();
            await LoadGalleryAsync();

            if (result.Ok &&
                !string.IsNullOrWhiteSpace(AppConfig.Settings.ScreenshotRoot) &&
                !Directory.Exists(AppConfig.ScreenshotRoot))
            {
                result = result with
                {
                    Message = result.Message + " 注意：备份中的截图目录当前不存在，请在设置中重新选择。",
                };
            }

            SetText("UserDataStatus", result.Message);
            SetText("SettingsStatus", result.Message);
            var dialog = new SimpleDialogWindow(
                result.Ok ? "导入成功" : "导入失败",
                result.Message,
                "确定");
            await dialog.ShowDialog<bool>(this);
        }
        catch (Exception ex)
        {
            SetText("UserDataStatus", "导入失败：" + ex.Message);
            AppLog.Error("导入用户数据失败", ex);
        }
        finally
        {
            _userDataBusy = false;
            SetUserDataButtonsEnabled(true);
        }
    }

    private void OnClearThumbnailCache(object? sender, RoutedEventArgs e)
    {
        try
        {
            var dir = Path.Combine(AppConfig.DataRoot, "data", "thumbs");
            if (!Directory.Exists(dir))
            {
                SetText("CacheStatus", "缩略图缓存已经是空的。");
                return;
            }

            var deleted = 0;
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    File.Delete(file);
                    deleted++;
                }
                catch
                {
                    // 正在被占用/无权限的文件跳过，不影响软件
                }
            }

            SetText("CacheStatus",
                $"已清理缩略图缓存：{deleted} 个文件。相册下次加载时会自动重新生成；自定义封面不会被删除。");
            RefreshCacheStats();
        }
        catch (Exception ex)
        {
            SetText("CacheStatus", "清理缩略图缓存失败：" + ex.Message);
        }
    }

    private static (int Count, long Bytes) GetDirectoryStats(string path)
    {
        if (!Directory.Exists(path)) return (0, 0);

        var count = 0;
        long bytes = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                count++;
                try { bytes += new FileInfo(file).Length; } catch { }
            }
        }
        catch { }
        return (count, bytes);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024:F1} MB";
        return $"{bytes / 1024.0 / 1024 / 1024:F2} GB";
    }

    // ---------- 工具 ----------

    private static string? FindToolLauncher()
    {
        const string exe = "ShotMerge.ImportTool.exe";
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "tools", "SteamImport", exe),
            Path.Combine(AppConfig.DataRoot, "primary-dotnet", "src", "ShotMerge.ImportTool",
                "bin", "Debug", "net8.0", exe),
            Path.Combine(AppConfig.DataRoot, "primary-dotnet", "src", "ShotMerge.ImportTool",
                "bin", "Release", "net8.0", exe),
            Path.Combine(AppConfig.DataRoot, "primary-dotnet", "src", "ShotMerge.ImportTool",
                "bin", "Release", "net8.0", "win-x64", "publish", exe),
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    private void RefreshToolStatus()
    {
        var path = FindToolLauncher();
        if (path is null)
        {
            SetText("ToolPathText", Path.Combine(AppContext.BaseDirectory, "tools", "SteamImport"));
            SetText("ToolStatusText",
                "未找到独立转换工具。请确认安装包完整，或重新解压包含 tools\\SteamImport 的版本。");
            return;
        }

        var dir = Path.GetDirectoryName(path) ?? AppContext.BaseDirectory;
        SetText("ToolPathText", dir);
        var size = 0L;
        try { size = new FileInfo(path).Length; } catch { }
        SetText("ToolStatusText",
            $"已找到独立工具：{Path.GetFileName(path)}（{FormatBytes(size)}）。" +
            " 点击“打开转换工具”会弹出命令行窗口；工具只读源截图。");
    }

    private void OnRefreshTool(object? sender, RoutedEventArgs e)
    {
        RefreshToolStatus();
        if (FindToolLauncher() is not null)
            SetText("ToolStatusText", "已重新检测：工具已就绪。");
    }

    private void OnOpenTool(object? sender, RoutedEventArgs e)
    {
        var path = FindToolLauncher();
        if (path is null)
        {
            RefreshToolStatus();
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                WorkingDirectory = Path.GetDirectoryName(path) ?? AppContext.BaseDirectory,
                UseShellExecute = true,
            });
            SetText("ToolStatusText", "已启动转换工具；它会在新的命令行窗口中运行。");
        }
        catch (Exception ex)
        {
            SetText("ToolStatusText", "启动工具失败：" + ex.Message);
        }
    }

    private void OnOpenToolFolder(object? sender, RoutedEventArgs e)
    {
        var path = FindToolLauncher();
        if (path is null)
        {
            RefreshToolStatus();
            return;
        }

        OpenFolder(Path.GetDirectoryName(path));
    }

    private async void OnTestName(object? sender, RoutedEventArgs e)
    {
        var text = C<TextBox>("TestAppIdBox")?.Text?.Trim();
        if (!long.TryParse(text, out var appId))
        {
            SetText("TestNameStatus", "请输入数字 AppID");
            return;
        }

        SetText("TestNameStatus", "查询中…");
        try
        {
            var language = C<TextBox>("GameLangBox")?.Text?.Trim();
            using var resolver = new GameNameResolver(
                string.IsNullOrWhiteSpace(language) ? "schinese" : language,
                Path.Combine(AppConfig.DataRoot, "config", "game-names.json"));

            var name = await resolver.ResolveAsync(appId, CancellationToken.None);
            SetText("TestNameStatus", name is null ? $"{appId} → 未查询到" : $"{appId} → {name}");
        }
        catch (Exception ex)
        {
            SetText("TestNameStatus", "查询失败：" + ex.Message);
        }
    }

    private async void OnPickFolder(object? sender, RoutedEventArgs e)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.StorageProvider is not { } storage) return;

            var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择 Steam 外部副本目录",
                AllowMultiple = false,
            });

            if (folders.Count == 0) return;
            var path = folders[0].TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return;

            if (C<TextBox>("RootPathBox") is { } root) root.Text = path;

            // 不自动勾选：让用户自己确认这是 Steam 外部副本目录。
            if (C<CheckBox>("ConfirmExternalCheck") is { } confirm)
                confirm.IsChecked = false;

            _externalPromptShown = false;
            var outside = !SafetyGuard.IsInside(AppConfig.DataRoot, path);

            if (outside)
            {
                SetText("SettingsStatus",
                    "这是软件目录之外的截图目录，请勾选“我确认这是 Steam 外部副本目录”。");
                await ShowExternalConfirmPromptAsync();
            }
            else
            {
                SetText("SettingsStatus", "目录已选择，将自动保存。");
            }

            ScheduleSettingsAutoSave();
        }
        catch (Exception ex)
        {
            SetText("SettingsStatus", "选择文件夹失败：" + ex.Message);
        }
    }

    private async Task ShowExternalConfirmPromptAsync()
    {
        if (_externalPromptShown) return;
        _externalPromptShown = true;

        var dialog = new SimpleDialogWindow(
            "需要确认截图目录",
            "这个目录在软件安装目录之外。\n\n请手动勾选“我确认这是 Steam 外部副本目录”，" +
            "软件才会保存并切换到该目录。\n\n这是为了提醒你不要误把系统目录或其他重要目录当成截图目录。",
            "知道了");

        await dialog.ShowDialog<bool>(this);
    }

    private void OnClearNameCache(object? sender, RoutedEventArgs e)
    {
        try
        {
            var path = Path.Combine(AppConfig.DataRoot, "config", "game-names.json");
            if (File.Exists(path)) File.Delete(path);
            SetText("SettingsStatus",
                "游戏名缓存已清空；重新整理即可重新查询。接收服务需重启软件后才会重新加载。");
            SetText("CacheStatus", "游戏名缓存已清空。");
            RefreshCacheStats();
        }
        catch (Exception ex)
        {
            SetText("SettingsStatus", "清空失败：" + ex.Message);
        }
    }

    private async Task ApplySettingsFromFormAsync()
    {
        if (_settingsSaveRunning)
        {
            _settingsSavePending = true;
            return;
        }

        _settingsSaveRunning = true;
        try
        {
            var root = C<TextBox>("RootPathBox")?.Text?.Trim();
            var device = C<TextBox>("DeviceNameBox")?.Text?.Trim();
            var portText = C<TextBox>("PortBox")?.Text?.Trim();
            var token = C<TextBox>("TokenBox")?.Text?.Trim();
            var gameLang = C<TextBox>("GameLangBox")?.Text?.Trim();
            var autoOrganize = C<CheckBox>("AutoOrganizeCheck")?.IsChecked ?? true;
            var autoStart = C<CheckBox>("AutoStartCheck")?.IsChecked ?? true;
            var lanAccess = C<CheckBox>("LanAccessCheck")?.IsChecked == true;
            var confirm = C<CheckBox>("ConfirmExternalCheck")?.IsChecked == true;

            string? fullRoot = null;
            var outside = false;

            if (!string.IsNullOrWhiteSpace(root))
            {
                fullRoot = Path.IsPathRooted(root)
                    ? Path.GetFullPath(root)
                    : Path.GetFullPath(Path.Combine(AppConfig.DataRoot, root));
                outside = !SafetyGuard.IsInside(AppConfig.DataRoot, fullRoot);
            }

            if (outside && !confirm)
            {
                SetText("SettingsStatus",
                    "目录在软件安装目录之外，请手动勾选“我确认这是 Steam 外部副本目录”。");
                return;
            }

            if (!string.IsNullOrWhiteSpace(fullRoot) && !Directory.Exists(fullRoot))
            {
                SetText("SettingsStatus", "目录不存在，未保存。");
                return;
            }

            if (!int.TryParse(portText, out var parsedPort) ||
                parsedPort <= 0 || parsedPort >= 65536)
            {
                SetText("SettingsStatus", "端口无效，未保存。请输入 1–65535。");
                return;
            }

            var current = AppConfig.Settings;
            var oldRoot = Path.GetFullPath(AppConfig.ScreenshotRoot);
            var oldPort = AppConfig.Port;
            var oldListen = AppConfig.ListenAddress;
            var oldLang = AppConfig.GameNameLanguage;

            // 只有用户真的切换开关时才写/删注册表，避免每次自动保存都碰启动项。
            var currentAutoStart = current.AutoStart ?? true;
            var autoStartNote = "";
            if (autoStart != currentAutoStart)
            {
                if (!AutoStartService.IsSupported || AppConfig.IsDevelopment)
                {
                    autoStart = currentAutoStart;
                    autoStartNote = AppConfig.IsDevelopment
                        ? " 开发模式不写开机启动项。"
                        : " 开机自启动仅支持 Windows。";
                }
                else if (AutoStartService.TrySet(autoStart, out var autoStartError))
                {
                    autoStartNote = autoStart
                        ? " 已开启开机自启动。"
                        : " 已关闭开机自启动。";
                }
                else
                {
                    autoStart = currentAutoStart;
                    autoStartNote = " 开机自启动设置失败：" + autoStartError;
                    if (C<CheckBox>("AutoStartCheck") is { } box)
                        box.IsChecked = currentAutoStart;
                }
            }

            var settings = new AppSettings
            {
                ScreenshotRoot = string.IsNullOrWhiteSpace(fullRoot)
                    ? null
                    : PathUtil.ToRelative(AppConfig.DataRoot, fullRoot),
                WorkRoot = string.IsNullOrWhiteSpace(current.WorkRoot)
                    ? null
                    : PathUtil.ToRelative(
                        AppConfig.DataRoot,
                        PathUtil.Resolve(AppConfig.DataRoot, current.WorkRoot)),
                DeviceName = string.IsNullOrWhiteSpace(device) ? null : device,
                ListenAddress = lanAccess ? "0.0.0.0" : "127.0.0.1",
                Port = parsedPort,
                Token = string.IsNullOrWhiteSpace(token) ? null : token,
                GameNameLanguage = string.IsNullOrWhiteSpace(gameLang) ? null : gameLang,
                AutoOrganize = autoOrganize,
                AutoStart = autoStart,
                TutorialShown = current.TutorialShown,
                AllowExternalRoot = confirm,
            };

            SettingsStore.Save(settings);
            AppConfig.ReloadSettings();

            var newRoot = Path.GetFullPath(AppConfig.ScreenshotRoot);
            var rootChanged = !SamePath(oldRoot, newRoot);
            var portChanged = oldPort != AppConfig.Port;
            var listenChanged = !string.Equals(
                oldListen, AppConfig.ListenAddress, StringComparison.OrdinalIgnoreCase);
            var langChanged = !string.Equals(
                oldLang, AppConfig.GameNameLanguage, StringComparison.OrdinalIgnoreCase);

            var defaultToken = string.IsNullOrWhiteSpace(token);
            var note = lanAccess && defaultToken
                ? " 局域网访问使用了默认令牌，建议改成自己的。"
                : "";

            if (portChanged || listenChanged)
            {
                var message = "已自动保存；端口/局域网监听需要重启软件后生效。" + note;
                SetText("SettingsStatus", message);
                SetText("StatusText", message);
                SetText("ConnectionStatus", message);
                await PromptRestartAsync();
                return;
            }

            if (rootChanged || langChanged)
            {
                SetText("SettingsStatus", "正在切换自动整理/接收服务…");
                SetText("StatusText", "正在切换自动整理/接收服务…");
                try
                {
                    await ServerRuntime.RestartAsync();
                    var message = "已自动保存并切换到新目录/语言。" + note;
                    SetText("SettingsStatus", message);
                    SetText("StatusText", message);
                    SetText("ConnectionStatus", message);
                    await LoadGalleryAsync();
                }
                catch (Exception ex)
                {
                    var message = "已保存，但服务切换失败：" + ex.Message + " 请重启软件。";
                    SetText("SettingsStatus", message);
                    SetText("StatusText", message);
                    AppLog.Error("切换服务失败", ex);
                }
            }
            else
            {
                var message = "已自动保存。" + note;
                SetText("SettingsStatus", message);
                SetText("StatusText", message);
                SetText("ConnectionStatus", message);
            }

            LoadDevices();
            _ = RefreshSidebarAsync();
            RefreshCacheStats();
        }
        catch (Exception ex)
        {
            SetText("SettingsStatus", "自动保存失败：" + ex.Message);
            SetText("StatusText", "设置保存失败：" + ex.Message);
            AppLog.Error("自动保存设置失败", ex);
        }
        finally
        {
            _settingsSaveRunning = false;
            if (_settingsSavePending)
            {
                _settingsSavePending = false;
                _settingsSaveTimer.Start();
            }
        }
    }

    private static bool SamePath(string a, string b)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(
            Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar),
            comparison);
    }

    private async Task PromptRestartAsync()
    {
        if (_restartPromptOpen) return;
        _restartPromptOpen = true;
        try
        {
            var dialog = new SimpleDialogWindow(
                "需要重启软件",
                "端口或局域网监听设置已保存，需要重启软件后生效。\n\n" +
                "重启会从当前软件安装位置启动新实例，不会改变数据目录。",
                "立即重启",
                "稍后");

            var restart = await dialog.ShowDialog<bool>(this);
            if (!restart)
            {
                SetText("SettingsStatus", "已保存；端口/局域网设置将在下次启动时生效。");
                return;
            }

            if (!AppRestartService.TryRestart(out var error))
            {
                SetText("SettingsStatus", "重启失败：" + error);
                SetText("StatusText", "重启失败：" + error);
                return;
            }

            App.ShutdownForRestart();
        }
        finally
        {
            _restartPromptOpen = false;
        }
    }

    // ---------- 相册：游戏详情 / 看图 ----------

    private void OnGameTilePressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control control && control.DataContext is GalleryItem item)
        {
            e.Handled = true;

            if (e.GetCurrentPoint(control).Properties.IsRightButtonPressed)
            {
                ShowGameContextMenu(control, item);
                return;
            }

            _ = OpenGameAsync(item);
        }
    }

    private void ShowGameContextMenu(Control anchor, GalleryItem item)
    {
        var menu = new ContextMenu();

        var rename = new MenuItem { Header = "重命名游戏" };
        rename.Click += (_, _) => ShowRename(item);
        menu.Items.Add(rename);

        menu.Items.Add(new Separator());

        var fromAlbum = new MenuItem { Header = "从当前游戏相册选择封面…" };
        fromAlbum.Click += async (_, _) =>
        {
            try { await PickCoverFromAlbumAsync(item); }
            catch (Exception ex) { SetText("StatusText", "选择封面失败：" + ex.Message); }
        };
        menu.Items.Add(fromAlbum);

        var fromPc = new MenuItem { Header = "从电脑选择封面…" };
        fromPc.Click += async (_, _) =>
        {
            try { await PickCoverFromPcAsync(item); }
            catch (Exception ex) { SetText("StatusText", "选择封面失败：" + ex.Message); }
        };
        menu.Items.Add(fromPc);

        if (CoverStore.Exists(item.AppId))
        {
            menu.Items.Add(new Separator());
            var reset = new MenuItem { Header = "恢复默认封面" };
            reset.Click += async (_, _) =>
            {
                CoverStore.Delete(item.AppId);
                await LoadGalleryAsync();
                SetText("StatusText", "已恢复默认封面");
            };
            menu.Items.Add(reset);
        }

        menu.Open(anchor);
    }

    private async Task PickCoverFromAlbumAsync(GalleryItem item)
    {
        var picker = new CoverPickerWindow(item);
        var path = await picker.ShowDialog<string?>(this);
        if (string.IsNullOrWhiteSpace(path)) return;
        await ShowCoverEditorAsync(item, path);
    }

    private async Task PickCoverFromPcAsync(GalleryItem item)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider is not { } storage) return;

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择封面图片",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("图片")
                {
                    Patterns = new[]
                    {
                        "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp", "*.gif", "*.avif",
                    },
                },
                FilePickerFileTypes.All,
            },
        });

        if (files.Count == 0) return;
        var path = files[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        await ShowCoverEditorAsync(item, path);
    }

    private async Task ShowCoverEditorAsync(GalleryItem item, string sourcePath)
    {
        var editor = new CoverEditorWindow(item.AppId, sourcePath);
        var saved = await editor.ShowDialog<bool>(this);
        if (!saved) return;

        await LoadGalleryAsync();
        SetText("StatusText", $"已更新封面：{item.Title}");
    }

    private void ShowRename(GalleryItem item)
    {
        _renameItem = item;
        SetText("RenameIdText", $"AppID {item.AppId} · 当前名称：{item.Title}");
        SetText("RenameStatus", "");

        if (C<TextBox>("RenameBox") is { } box)
        {
            box.Text = item.Title;
            Dispatcher.UIThread.Post(() =>
            {
                box.Focus();
                box.SelectAll();
            });
        }

        if (C<Grid>("RenameOverlay") is { } overlay) overlay.IsVisible = true;
    }

    private void HideRename()
    {
        _renameItem = null;
        if (C<Grid>("RenameOverlay") is { } overlay) overlay.IsVisible = false;
        SetText("RenameStatus", "");
    }

    private void OnRenameCancel(object? sender, RoutedEventArgs e) => HideRename();

    private async void OnRenameSave(object? sender, RoutedEventArgs e)
    {
        if (_renameItem is null) return;

        var item = _renameItem;
        var input = C<TextBox>("RenameBox")?.Text?.Trim();
        if (string.IsNullOrWhiteSpace(input))
        {
            SetText("RenameStatus", "名字不能为空");
            return;
        }

        var safeName = Naming.SanitizeName(input);
        if (string.IsNullOrWhiteSpace(safeName))
        {
            SetText("RenameStatus", "名字不合法");
            return;
        }

        var oldFolder = item.FolderPath;
        if (!Directory.Exists(oldFolder))
        {
            SetText("RenameStatus", "原文件夹不存在，无法重命名");
            return;
        }

        var parent = Path.GetDirectoryName(oldFolder);
        if (string.IsNullOrEmpty(parent))
        {
            SetText("RenameStatus", "无法确定父目录");
            return;
        }

        var target = Path.Combine(parent, Naming.BuildFolderName(safeName, item.AppId));

        var oldFull = Path.GetFullPath(oldFolder).TrimEnd(Path.DirectorySeparatorChar);
        var newFull = Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar);

        if (string.Equals(oldFull, newFull, StringComparison.OrdinalIgnoreCase))
        {
            HideRename();
            return;
        }

        if (Directory.Exists(target))
        {
            SetText("RenameStatus", "同名文件夹已存在");
            return;
        }

        try
        {
            await ArchiveStore.ArchiveLock.WaitAsync();
            try
            {
                Directory.Move(oldFolder, target);
            }
            finally
            {
                ArchiveStore.ArchiveLock.Release();
            }

            HideRename();
            await LoadGalleryAsync();
            SetText("StatusText", $"已重命名为 {Path.GetFileName(target)}");
        }
        catch (Exception ex)
        {
            SetText("RenameStatus", "重命名失败：" + ex.Message);
        }
    }

    private Task OpenGameAsync(GalleryItem item) =>
        OpenGameAsync(item, ThumbBatchSize, 0);

    private async Task OpenGameAsync(
        GalleryItem item,
        int restoreThumbCount,
        double restoreOffset)
    {
        _gameCts?.Cancel();
        _gameCts?.Dispose();
        _gameCts = new CancellationTokenSource();
        var ct = _gameCts.Token;

        CloseViewer();
        DisposeScreenshots();
        _screenshotMultiSelect = false;
        UpdateScreenshotSelectionUi();

        _currentGame = item;

        if (C<TextBlock>("GameTitle") is { } title) title.Text = item.Title;
        if (C<Grid>("GameOverlay") is { } overlay) overlay.IsVisible = true;

        var root = Path.GetFullPath(AppConfig.ScreenshotRoot);
        var work = Path.GetFullPath(AppConfig.WorkRoot);
        var sources = SourceRegistry.Load(work, root);

        // 全部条目立即加入集合显示；不读图片。
        foreach (var path in item.Files)
        {
            var name = Path.GetFileName(path);

            // 防御：即使传入的列表混了别的游戏，也绝不显示到当前相册。
            if (ScreenshotName.TryParse(name, out var fileAppId) && fileAppId != item.AppId)
                continue;

            var timeText = "";
            var time = DateTime.MinValue;

            if (ScreenshotName.TryParse(name, out _, out var ts) && ts != default)
            {
                time = ts;
                timeText = ts.ToString("yyyy-MM-dd HH:mm:ss");
            }

            _currentScreenshots.Add(new ScreenshotItem
            {
                Path = path,
                Name = name,
                TimeText = timeText,
                Source = sources.Get(path) ?? AppConfig.DeviceName,
                AppId = item.AppId,
                Time = time,
            });
        }

        _thumbRequested.Clear();
        _thumbLoading = false;
        _screenshotSortDescending = true;
        ApplyScreenshotSort();
        UpdateThumbProgress(item);
        Dispatcher.UIThread.Post(UpdateScreenshotColumns);

        // 首屏至少 80 张；删除后重开相册时，补回原来的已请求数量并恢复滚动位置。
        await LoadInitialThumbnailsAsync(
            item,
            ct,
            Math.Max(ThumbBatchSize, restoreThumbCount),
            restoreOffset);
    }

    private async Task LoadInitialThumbnailsAsync(
        GalleryItem game,
        CancellationToken ct,
        int targetRequested,
        double restoreOffset)
    {
        try
        {
            while (!ct.IsCancellationRequested &&
                   _thumbRequested.Count < targetRequested &&
                   _currentScreenshots.Any(s => !_thumbRequested.Contains(s)))
            {
                if (_thumbLoading)
                {
                    await Task.Delay(20, ct);
                    continue;
                }
                await LoadNextThumbBatchAsync(game, ct);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!ct.IsCancellationRequested && restoreOffset > 0)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (C<ScrollViewer>("ScreenshotScroll") is { } scroll)
                    scroll.Offset = new Vector(0, restoreOffset);
            });
        }
    }

    private void UpdateThumbProgress(GalleryItem game)
    {
        var total = _currentScreenshots.Count;
        var loaded = _currentScreenshots.Count(s => s.Thumb is not null);
        var remaining = _currentScreenshots.Any(s => !_thumbRequested.Contains(s));

        SetText("GameSubtitle", loaded < total
            ? $"{game.AppId} · {total} 张 · 已加载 {loaded} 张缩略图"
            : $"{game.AppId} · {total} 张 · 来自 {game.Source}");

        if (_screenshotMultiSelect)
        {
            UpdateScreenshotSelectionUi();
        }
        else
        {
            SetText("GameHint", remaining
                ? "向下滚动自动加载剩余缩略图 · 点击图片全屏查看 · 右键删除并排除"
                : "点击图片全屏查看 · ← → 切换 · Esc 返回 · 右键删除并排除");
        }
    }

    private void LoadMoreThumbs()
    {
        if (_thumbLoading || _currentGame is null) return;
        if (_gameCts?.IsCancellationRequested == true) return;
        if (!_currentScreenshots.Any(s => !_thumbRequested.Contains(s))) return;

        var ct = _gameCts?.Token ?? CancellationToken.None;
        _ = LoadNextThumbBatchAsync(_currentGame, ct);
    }

    private void TryAutoLoadMore()
    {
        if (_thumbLoading || _currentGame is null) return;
        if (_gameCts?.IsCancellationRequested == true) return;

        var firstUnloaded = -1;
        for (var i = 0; i < _currentScreenshots.Count; i++)
        {
            if (_thumbRequested.Contains(_currentScreenshots[i])) continue;
            firstUnloaded = i;
            break;
        }
        if (firstUnloaded < 0) return;
        if (C<ScrollViewer>("ScreenshotScroll") is not { } scroll) return;

        // 不能只等到绝对底部才加载：用户滚到第一张未加载的图片附近时就补下一批。
        // 卡片约 154px 高；多预取约两行，滚动时基本不会看到大片空白占位。
        var columns = Math.Max(
            1,
            (C<ItemsControl>("ScreenshotItems")?.ItemsPanelRoot as UniformGrid)?.Columns ?? 4);
        var firstUnloadedTop = (firstUnloaded / columns) * 154.0;
        var viewportBottom = scroll.Offset.Y + scroll.Viewport.Height;
        var nearFirstUnloaded = viewportBottom >= firstUnloadedTop - 320;
        var nearBottom = viewportBottom >= scroll.Extent.Height - 400;
        if (!nearFirstUnloaded && !nearBottom) return;

        AppLog.Info(
            $"缩略图自动加载: firstUnloaded={firstUnloaded}, columns={columns}, " +
            $"viewportBottom={viewportBottom:F0}, firstUnloadedTop={firstUnloadedTop:F0}, " +
            $"nearBottom={nearBottom}");
        LoadMoreThumbs();
    }

    private void OnScreenshotScroll(object? sender, ScrollChangedEventArgs e) =>
        TryAutoLoadMore();

    private void OnScreenshotWheel(object? sender, PointerWheelEventArgs e)
    {
        // ScrollChanged 在某些滚轮/触控板路径下可能延迟；滚轮后再检查一次。
        Dispatcher.UIThread.Post(TryAutoLoadMore, DispatcherPriority.Background);
    }

    private void OnScreenshotLayoutUpdated(object? sender, EventArgs e)
    {
        if (C<Grid>("GameOverlay")?.IsVisible != true) return;
        var now = DateTime.UtcNow;
        if ((now - _lastScreenshotLayoutCheckUtc).TotalMilliseconds < 180) return;
        _lastScreenshotLayoutCheckUtc = now;
        TryAutoLoadMore();
    }

    private async Task LoadNextThumbBatchAsync(GalleryItem game, CancellationToken ct)
    {
        if (_thumbLoading) return;
        _thumbLoading = true;

        try
        {
            // 按“尚未请求过”的条目分批，而不是按索引 Skip。
            // 这样日期正序/倒序切换后，不会跳图或重复加载，也不会串相册。
            var batch = _currentScreenshots
                .Where(s => !_thumbRequested.Contains(s))
                .Take(ThumbBatchSize)
                .ToList();

            if (batch.Count == 0)
            {
                UpdateThumbProgress(game);
                return;
            }

            foreach (var screenshot in batch)
                _thumbRequested.Add(screenshot);

            AppLog.Info(
                $"缩略图批次开始: appId={game.AppId}, batch={batch.Count}, " +
                $"requested={_thumbRequested.Count}/{_currentScreenshots.Count}");

            await Parallel.ForEachAsync(
                batch,
                new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
                async (screenshot, token) =>
                {
                    Bitmap? thumb;
                    try
                    {
                        thumb = await LoadThumbnailBoundedAsync(screenshot.Path, 360, token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch
                    {
                        return;
                    }

                    if (thumb is null || token.IsCancellationRequested)
                    {
                        DisposeLater(thumb);
                        return;
                    }

                    Dispatcher.UIThread.Post(() =>
                    {
                        if (token.IsCancellationRequested)
                        {
                            DisposeLater(thumb);
                            return;
                        }
                        screenshot.Thumb = thumb;
                    });
                });

            if (!ct.IsCancellationRequested)
            {
                UpdateThumbProgress(game);
                AppLog.Info(
                    $"缩略图批次完成: appId={game.AppId}, " +
                    $"loaded={_currentScreenshots.Count(x => x.Thumb is not null)}/{_currentScreenshots.Count}, " +
                    $"requested={_thumbRequested.Count}");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                SetText("GameSubtitle", "缩略图加载失败：" + ex.Message);
        }
        finally
        {
            // 只有当前相册的加载任务才能复位标志，避免旧任务干扰新相册。
            if (_gameCts is not null && _gameCts.Token == ct)
            {
                _thumbLoading = false;
                // 如果首屏还没填满，或用户已经在底部，继续补齐下一批；
                // 仍然逐批加载，不一次性读取整本相册。
                if (!ct.IsCancellationRequested)
                    Dispatcher.UIThread.Post(TryAutoLoadMore);
            }
        }
    }

    private static async Task<Bitmap?> LoadThumbnailBoundedAsync(
        string path,
        int width,
        CancellationToken ct)
    {
        // 单张图片下载/解码过慢时不能拖死整批；超时后释放它，下一批仍可继续。
        var task = Task.Run(() => LoadThumbnail(path, width), CancellationToken.None);
        try
        {
            return await task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        }
        catch (TimeoutException)
        {
            _ = task.ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion)
                    DisposeLater(t.Result);
            }, TaskScheduler.Default);
            return null;
        }
        catch (OperationCanceledException)
        {
            _ = task.ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion)
                    DisposeLater(t.Result);
            }, TaskScheduler.Default);
            throw;
        }
    }

    private void DisposeScreenshots()
    {
        var count = _currentScreenshots.Count;

        foreach (var item in _currentScreenshots)
            DisposeLater(item.Thumb);

        _currentScreenshots.Clear();
        _thumbRequested.Clear();
        _thumbLoading = false;

        // 关闭大相册后触发一次后台 GC，尽量把工作集还给系统。
        if (count > 100)
            ScheduleMemoryTrim();
    }

    private static void ScheduleMemoryTrim()
    {
        _ = Task.Delay(TimeSpan.FromSeconds(6)).ContinueWith(_ =>
        {
            try
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            }
            catch { }
        });
    }

    private void OnScreenshotPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control control || control.DataContext is not ScreenshotItem item)
            return;

        e.Handled = true;

        if (e.GetCurrentPoint(control).Properties.IsRightButtonPressed)
        {
            ShowScreenshotContextMenu(control, item);
            return;
        }

        if (_screenshotMultiSelect)
        {
            item.IsSelected = !item.IsSelected;
            UpdateScreenshotSelectionUi();
            return;
        }

        var index = _currentScreenshots.IndexOf(item);
        if (index >= 0) _ = ShowViewerAsync(index);
    }

    private void OnToggleScreenshotMulti(object? sender, RoutedEventArgs e)
    {
        _screenshotMultiSelect = !_screenshotMultiSelect;
        if (!_screenshotMultiSelect)
        {
            foreach (var item in _currentScreenshots)
                item.IsSelected = false;
        }

        UpdateScreenshotSelectionUi();
    }

    private void UpdateScreenshotSelectionUi()
    {
        if (C<Button>("ScreenshotMultiButton") is { } multi)
            multi.Content = _screenshotMultiSelect ? "退出多选" : "多选";

        if (C<Button>("ScreenshotDeleteButton") is { } delete)
            delete.IsVisible = _screenshotMultiSelect;

        if (_screenshotMultiSelect)
        {
            var selected = _currentScreenshots.Count(x => x.IsSelected);
            SetText("GameHint",
                $"多选模式 · 已选 {selected} 张 · 点击照片选择/取消 · 右键也可删除并排除");
        }
        else if (_currentScreenshots.Count > 0)
        {
            SetText("GameHint", "点击图片全屏查看 · 右键删除并排除 · 多选可批量处理");
        }
    }

    private void ShowScreenshotContextMenu(Control anchor, ScreenshotItem item)
    {
        var menu = new ContextMenu();
        var delete = new MenuItem
        {
            Header = "删除本照片并向次要机提示永不上传此照片",
        };
        delete.Click += async (_, _) =>
        {
            if (!await ConfirmDeleteAndExcludeAsync(new[] { item }))
                return;
            await DeleteAndExcludeScreenshotsAsync(new[] { item });
        };
        menu.Items.Add(delete);
        menu.Open(anchor);
    }

    private async void OnDeleteSelectedScreenshots(object? sender, RoutedEventArgs e)
    {
        var selected = _currentScreenshots.Where(x => x.IsSelected).ToList();
        if (selected.Count == 0)
        {
            SetText("StatusText", "请先选择要删除的照片。");
            return;
        }

        if (!await ConfirmDeleteAndExcludeAsync(selected))
            return;
        await DeleteAndExcludeScreenshotsAsync(selected);
    }

    private async Task<bool> ConfirmDeleteAndExcludeAsync(IReadOnlyList<ScreenshotItem> items)
    {
        var count = items.Count;
        var detail = count == 1 ? items[0].Name : $"选中的 {count} 张照片";
        var dialog = new SimpleDialogWindow(
            "删除照片并永久排除",
            $"将从本机相册删除 {detail}，并通知所有次要机器以后不要上传同名照片。\n\n" +
            "删除后不可恢复；如果当前没有次要机器在线，主要机器会记住这条排除记录，" +
            "等下次有次要机器连接/上传时再让它遵守。\n\n确定继续？",
            "删除并排除",
            "取消");
        return await dialog.ShowDialog<bool>(this);
    }

    private async Task DeleteAndExcludeScreenshotsAsync(IReadOnlyList<ScreenshotItem> items)
    {
        if (items.Count == 0) return;

        var root = Path.GetFullPath(AppConfig.ScreenshotRoot);
        var work = Path.GetFullPath(AppConfig.WorkRoot);
        var exclusions = ExclusionStore.Load(work);
        var deleted = 0;
        var failed = 0;

        // 删除后要重新打开相册；记住当前已请求的缩略图数量和滚动位置，
        // 否则删掉后面位置的图片后，缩略图会回到第一批，看起来像全部消失。
        var oldOffset = C<ScrollViewer>("ScreenshotScroll")?.Offset.Y ?? 0;
        var oldRequested = _thumbRequested.Count;

        foreach (var item in items)
        {
            // 用户已经明确确认：先登记排除，再删除；即使删除失败也不会再被补传。
            exclusions.Add(item.Name, item.AppId);
            try
            {
                var path = Path.GetFullPath(item.Path);
                if (SafetyGuard.IsInside(root, path) && File.Exists(path))
                {
                    File.Delete(path);
                    deleted++;
                }
                else
                {
                    failed++;
                }
            }
            catch (Exception ex)
            {
                failed++;
                AppLog.Warn($"删除照片失败：{item.Path} {ex.Message}");
            }
        }

        try
        {
            exclusions.Save();
        }
        catch (Exception ex)
        {
            AppLog.Error("保存永不上传排除记录失败", ex);
            SetText("StatusText", "照片已处理，但排除记录保存失败；请检查 data/work 写入权限。");
        }

        _screenshotMultiSelect = false;
        UpdateScreenshotSelectionUi();
        SetText("StatusText",
            $"已删除 {deleted} 张，失败 {failed} 张；已通知次要机以后不要上传这些照片。");

        var appId = _currentGame?.AppId;
        await LoadGalleryAsync();
        var refreshed = appId is null
            ? null
            : _allItems.FirstOrDefault(x => x.AppId == appId.Value);
        if (refreshed is not null)
            await OpenGameAsync(refreshed, oldRequested, oldOffset);
        else
            OnGameBack(null, new RoutedEventArgs());
    }

    private async Task ShowViewerAsync(int index)
    {
        if (_currentScreenshots.Count == 0) return;

        index = Math.Clamp(index, 0, _currentScreenshots.Count - 1);
        _viewerIndex = index;
        var item = _currentScreenshots[index];

        if (C<Grid>("ViewerOverlay") is { } overlay) overlay.IsVisible = true;
        SetText("ViewerTitle", item.Name);
        SetText("ViewerMeta", $"{item.TimeText} · 来自 {item.Source} · AppID {item.AppId}");

        if (C<Image>("ViewerImage") is { } viewerImage)
            viewerImage.Source = null;
        SetText("ViewerFooter", "正在加载图片…");

        try
        {
            var bitmap = await Task.Run(() => LoadViewerBitmap(item.Path, 1600));

            // 加载期间用户可能已关闭或切换到别的图
            if (C<Grid>("ViewerOverlay")?.IsVisible != true || _viewerIndex != index)
            {
                DisposeLater(bitmap);
                return;
            }

            DisposeLater(_viewerBitmap);
            _viewerBitmap = bitmap;
            if (C<Image>("ViewerImage") is { } image) image.Source = bitmap;
            SetText("ViewerFooter",
                $"{index + 1} / {_currentScreenshots.Count} · ← → 切换 · Esc 关闭");
        }
        catch (Exception ex)
        {
            SetText("ViewerFooter", "无法加载图片：" + ex.Message);
        }
    }

    private void OnViewerPrev(object? sender, RoutedEventArgs e)
    {
        if (_viewerIndex > 0) _ = ShowViewerAsync(_viewerIndex - 1);
    }

    private void OnViewerNext(object? sender, RoutedEventArgs e)
    {
        if (_viewerIndex >= 0 && _viewerIndex < _currentScreenshots.Count - 1)
            _ = ShowViewerAsync(_viewerIndex + 1);
    }

    private void OnViewerClose(object? sender, RoutedEventArgs e) => CloseViewer();

    private void CloseViewer()
    {
        if (C<Grid>("ViewerOverlay") is { } overlay) overlay.IsVisible = false;
        if (C<Image>("ViewerImage") is { } image) image.Source = null;

        DisposeLater(_viewerBitmap);
        _viewerBitmap = null;
        _viewerIndex = -1;
    }

    private void OnGameBack(object? sender, RoutedEventArgs e)
    {
        _screenshotMultiSelect = false;
        UpdateScreenshotSelectionUi();
        CloseViewer();
        _gameCts?.Cancel();
        DisposeScreenshots();
        _currentGame = null;

        if (C<Grid>("GameOverlay") is { } overlay) overlay.IsVisible = false;
    }

    private void OnOpenRootFolder(object? sender, RoutedEventArgs e) =>
        OpenFolder(Path.GetFullPath(AppConfig.ScreenshotRoot));

    private void OnOpenGameFolder(object? sender, RoutedEventArgs e) =>
        OpenFolder(_currentGame?.FolderPath);

    private void OnOpenViewerFolder(object? sender, RoutedEventArgs e)
    {
        if (_viewerIndex < 0 || _viewerIndex >= _currentScreenshots.Count) return;
        OpenFolder(Path.GetDirectoryName(_currentScreenshots[_viewerIndex].Path));
    }

    private static FileStream OpenImage(string path) =>
        new(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);

    /// <summary>
    /// 延迟释放位图。渲染器可能还持有上一帧的引用，立即 Dispose 会导致
    /// Image.Render 访问已释放的 Bitmap 并崩溃。
    /// </summary>
    private static void DisposeLater(Bitmap? bitmap)
    {
        if (bitmap is null) return;

        _ = Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ =>
        {
            try
            {
                Dispatcher.UIThread.Post(bitmap.Dispose);
            }
            catch
            {
                try { bitmap.Dispose(); } catch { }
            }
        });
    }

    /// <summary>
    /// 缩略图缓存：按“路径+大小+修改时间+宽度”缓存到 data/thumbs。
    /// 第二次打开同一个相册时直接读缓存，不再从 OneDrive/磁盘重新解码。
    /// </summary>
    internal static Bitmap LoadThumbnail(string path, int width)
    {
        string? cachePath = null;
        try
        {
            cachePath = ThumbnailCachePath(path, width);
        }
        catch
        {
            // 文件信息读取失败时退化为不缓存
        }

        if (cachePath is not null)
        {
            try
            {
                if (File.Exists(cachePath))
                {
                    using var cached = new FileStream(
                        cachePath, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: false);
                    return Bitmap.DecodeToWidth(cached, width);
                }
            }
            catch
            {
                // 缓存损坏，重新生成
            }
        }

        if (HdrImageDecoder.IsAvif(path))
            return HdrImageDecoder.LoadThumbnail(path, width, cachePath)
                ?? throw new InvalidOperationException("AVIF 解码失败");

        using var stream = OpenImage(path);
        var bitmap = Bitmap.DecodeToWidth(stream, width);

        if (cachePath is not null)
        {
            try
            {
                var dir = Path.GetDirectoryName(cachePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                using var output = new FileStream(
                    cachePath, FileMode.Create, FileAccess.Write, FileShare.None);
                bitmap.Save(output);
            }
            catch
            {
                // 写缓存失败不影响显示
            }
        }

        return bitmap;
    }

    private static Bitmap LoadViewerBitmap(string path, int width)
    {
        if (HdrImageDecoder.IsAvif(path))
        {
            var cachePath = ThumbnailCachePath(path, width);
            return HdrImageDecoder.LoadThumbnail(path, width, cachePath)
                ?? throw new InvalidOperationException("AVIF 解码失败");
        }

        using var stream = OpenImage(path);
        return Bitmap.DecodeToWidth(stream, width);
    }

    private static string ThumbnailCachePath(string imagePath, int width)
    {
        var info = new FileInfo(imagePath);
        var key = $"{imagePath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{width}";
        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

        return Path.Combine(AppConfig.DataRoot, "data", "thumbs", $"{hash}_{width}.png");
    }

    private static void OpenFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;

        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"")
                {
                    UseShellExecute = true,
                });
            }
            else
            {
                Process.Start(new ProcessStartInfo("xdg-open", folder)
                {
                    UseShellExecute = true,
                });
            }
        }
        catch { /* 打开资源管理器失败不影响软件 */ }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (C<Grid>("RenameOverlay")?.IsVisible == true)
        {
            if (e.Key == Key.Escape)
            {
                HideRename();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Enter)
            {
                OnRenameSave(null, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
        }

        if (C<Grid>("ViewerOverlay")?.IsVisible == true)
        {
            switch (e.Key)
            {
                case Key.Escape:
                    CloseViewer();
                    e.Handled = true;
                    break;
                case Key.Left:
                    OnViewerPrev(null, new RoutedEventArgs());
                    e.Handled = true;
                    break;
                case Key.Right:
                    OnViewerNext(null, new RoutedEventArgs());
                    e.Handled = true;
                    break;
            }
            return;
        }

        if (C<Grid>("GameOverlay")?.IsVisible == true && e.Key == Key.Escape)
        {
            OnGameBack(null, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    // ---------- 托盘/关闭 ----------

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!App.IsExiting)
        {
            AppLog.Info("主窗口关闭：隐藏到托盘");
            e.Cancel = true;
            CloseTutorialWindow();
            Hide();
            return;
        }

        AppLog.Info("主窗口关闭：准备退出进程");
        CloseTutorialWindow();
        base.OnClosing(e);
    }
}
