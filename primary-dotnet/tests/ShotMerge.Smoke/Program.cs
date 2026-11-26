using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Skia;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ShotMerge.App;
using ShotMerge.Server;
using ShotMerge.Core;
using ImageMagick;

Environment.SetEnvironmentVariable("SHOTMERGE_TEST_NO_TUTORIAL", "1");

var tutorialPreview = Environment.GetEnvironmentVariable("SHOTMERGE_TEST_TUTORIAL_PREVIEW") == "1";
var builder = AppBuilder.Configure<App>()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = !tutorialPreview });
if (tutorialPreview) builder = builder.UseSkia();
builder.SetupWithoutStarting();

if (tutorialPreview)
{
    var previewTutorialWindow = new TutorialWindow();
    previewTutorialWindow.Show();
    for (var i = 0; i < 20; i++)
    {
        Dispatcher.UIThread.RunJobs();
        Thread.Sleep(50);
    }

    var tutorialPreviewPages = new (string Toc, string Label)[]
    {
        ("TocWelcome", "welcome"),
        ("TocVersions", "versions"),
        ("TocBasics", "basics"),
        ("TocNewUser", "new-user"),
        ("TocCase1", "case1"),
        ("TocCase2", "case2"),
        ("TocFull", "full"),
        ("TocInterop", "interop"),
        ("TocLan", "lan"),
        ("TocSecondaryInstall", "secondary-install"),
        ("TocSecondaryUsage", "secondary-usage"),
        ("TocSecondaryWindowsInstall", "secondary-windows-install"),
        ("TocSecondaryWindowsUsage", "secondary-windows-usage"),
        ("TocHistory", "history"),
        ("TocFaq", "faq"),
    };
    for (var shot = 0; shot < tutorialPreviewPages.Length; shot++)
    {
        var (tocName, label) = tutorialPreviewPages[shot];
        previewTutorialWindow.FindControl<Button>(tocName)
            ?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(40);
        }
        var frame = previewTutorialWindow.CaptureRenderedFrame();
        if (frame is null) throw new Exception("教程预览渲染失败");
        var previewPath = Path.Combine("/tmp/opencode", $"tutorial-preview-{shot:00}-{label}.png");
        using (var stream = File.Create(previewPath))
            frame.Save(stream);
        Console.WriteLine("TUTORIAL PREVIEW -> " + previewPath);
    }
    return;
}

var window = new MainWindow();
window.Show();
Dispatcher.UIThread.RunJobs();

// AppID 7 特例：旧的任意 *_7 文件夹要归一化为系统界面截图。
var specialRoot = Path.Combine(AppConfig.DataRoot, ".sandbox", "appid7-check");
if (Directory.Exists(specialRoot)) Directory.Delete(specialRoot, recursive: true);
Directory.CreateDirectory(Path.Combine(specialRoot, "未查询到游戏名_7"));
var specialName = new ArchiveStore(specialRoot).EnsureSpecialFolderName(Naming.SteamShellAppId);
var specialExpected = Path.Combine(specialRoot, "steam系统界面截图_7");
var specialOk = specialName is not null &&
    string.Equals(Path.GetFullPath(specialName), Path.GetFullPath(specialExpected), StringComparison.OrdinalIgnoreCase) &&
    Directory.Exists(specialExpected);
Console.WriteLine($"SMOKE AppID 7 特殊命名 = {specialOk}");
if (!specialOk) throw new Exception("AppID 7 没有归一化为 steam系统界面截图");
Directory.Delete(specialRoot, recursive: true);

// 教程窗口必须是非模态的：打开后主窗口仍可操作，且不会重复打开。
var showTutorial = typeof(MainWindow).GetMethod(
    "ShowTutorialWindow",
    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
if (showTutorial is null) throw new Exception("找不到 ShowTutorialWindow");
showTutorial.Invoke(window, null);
Dispatcher.UIThread.RunJobs();
var tutorialField = typeof(MainWindow).GetField(
    "_tutorialWindow",
    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
var tutorialWindow = tutorialField?.GetValue(window) as TutorialWindow;
var toolsWhileTutorial = window.FindControl<Button>("NavTools");
toolsWhileTutorial?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
Dispatcher.UIThread.RunJobs();
Console.WriteLine(
    $"SMOKE 教程非模态 = {tutorialWindow?.IsVisible}, 主窗口仍可见 = {window.IsVisible}");
if (tutorialWindow?.IsVisible != true || !window.IsVisible)
    throw new Exception("教程窗口阻塞或没有打开");

// 教程必须是分页显示：点一个目录只显示对应内容，不能把所有章节连在一起。
var tutorialPages = new (string Toc, string Section)[]
{
    ("TocWelcome", "SecWelcome"),
    ("TocVersions", "SecVersions"),
    ("TocBasics", "SecBasics"),
    ("TocNewUser", "SecNewUser"),
    ("TocCase1", "SecCase1"),
    ("TocCase2", "SecCase2"),
    ("TocFull", "SecFull"),
    ("TocInterop", "SecInterop"),
    ("TocLan", "SecLan"),
    ("TocSecondaryInstall", "SecSecondaryInstall"),
    ("TocSecondaryUsage", "SecSecondaryUsage"),
    ("TocSecondaryWindowsInstall", "SecSecondaryWindowsInstall"),
    ("TocSecondaryWindowsUsage", "SecSecondaryWindowsUsage"),
    ("TocHistory", "SecHistory"),
    ("TocFaq", "SecFaq"),
};
var tutorialPageErrors = 0;
foreach (var (tocName, sectionName) in tutorialPages)
{
    var toc = tutorialWindow.FindControl<Button>(tocName);
    if (toc is null)
    {
        tutorialPageErrors++;
        continue;
    }
    toc.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    Dispatcher.UIThread.RunJobs();
    var section = tutorialWindow.FindControl<Control>(sectionName);
    if (section is null || !section.IsVisible) tutorialPageErrors++;
}
tutorialWindow.FindControl<Button>("TocWelcome")?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
Dispatcher.UIThread.RunJobs();
var tutorialWelcome = tutorialWindow.FindControl<Control>("SecWelcome");
var tutorialVersions = tutorialWindow.FindControl<Control>("SecVersions");
var tutorialLan = tutorialWindow.FindControl<Control>("SecLan");
var tutorialTocWelcome = tutorialWindow.FindControl<Button>("TocWelcome");
var tutorialTocVersions = tutorialWindow.FindControl<Button>("TocVersions");
var tutorialSplitOk = tutorialPageErrors == 0 &&
    tutorialWelcome?.IsVisible == true &&
    tutorialVersions?.IsVisible == false &&
    tutorialLan is not null;
var tutorialGroupStyleOk = tutorialTocWelcome?.Classes.Contains("group") == true &&
    tutorialTocVersions?.Classes.Contains("group") == true;
Console.WriteLine(
    $"SMOKE 教程分页 = {tutorialPageErrors == 0}, 目录项 = {tutorialPages.Length}, " +
    $"01/02 分组样式 = {tutorialGroupStyleOk}, 局域网教程 = {tutorialLan is not null}");
if (!tutorialSplitOk) throw new Exception("教程分页显示不正确");
if (!tutorialGroupStyleOk) throw new Exception("教程 01/02 目录样式没有使用分组样式");
if (tutorialLan is null) throw new Exception("教程缺少主要机器版本开启局域网");

tutorialWindow.Close();
Dispatcher.UIThread.RunJobs();

var gallery = window.FindControl<ItemsControl>("GalleryItems");
for (var i = 0; i < 60; i++)
{
    Dispatcher.UIThread.RunJobs();
    if (gallery?.ItemsSource is not null) break;
    Thread.Sleep(50);
}

var count = gallery?.ItemsSource?.Cast<object>().Count() ?? 0;
Console.WriteLine($"SMOKE 相册卡片数 = {count}");

// AVIF 按需解码（Magick.NET）冒烟。
var avifPath = Path.Combine(AppConfig.DataRoot, ".sandbox", "avif-smoke.avif");
try
{
    using (var avif = new MagickImage(MagickColors.Red, 320, 180))
    {
        avif.Format = MagickFormat.Avif;
        avif.Write(avifPath);
    }
    var info = new MagickImageInfo(avifPath);
    Console.WriteLine($"SMOKE AVIF 源尺寸 = {info.Width}x{info.Height}");

    var loadThumbnail = typeof(MainWindow).GetMethod(
        "LoadThumbnail",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
    if (loadThumbnail is null) throw new Exception("找不到 LoadThumbnail");
    var avifBitmap = (Bitmap?)loadThumbnail.Invoke(null, new object[] { avifPath, 360 });
    Console.WriteLine($"SMOKE AVIF 解码 = {avifBitmap is not null}, 尺寸 = {avifBitmap?.PixelSize}");
    if (avifBitmap is null || avifBitmap.PixelSize.Width <= 0)
        throw new Exception("AVIF 解码失败");
    avifBitmap.Dispose();

    // AVIF 必须被 GalleryScanner 计入相册。
    var avifGalleryRoot = Path.Combine(AppConfig.DataRoot, ".sandbox", "avif-gallery");
    if (Directory.Exists(avifGalleryRoot)) Directory.Delete(avifGalleryRoot, recursive: true);
    var avifGameDir = Path.Combine(avifGalleryRoot, "AVIF Game_9999997");
    Directory.CreateDirectory(avifGameDir);
    File.Copy(avifPath, Path.Combine(avifGameDir, "9999997_20261115170000_1.avif"));
    var avifGroups = GalleryScanner.Scan(avifGalleryRoot);
    Console.WriteLine($"SMOKE AVIF 相册分组 = {avifGroups.Count}, 张数 = {avifGroups.Sum(g => g.Count)}");
    if (avifGroups.Count != 1 || avifGroups[0].Count != 1)
        throw new Exception("AVIF 没有进入相册分组");
    Directory.Delete(avifGalleryRoot, recursive: true);

    // 自定义封面存储 + 清理缩略图缓存不影响自定义封面。
    var coverSource = Directory.GetFiles(
        Path.Combine(AppConfig.DataRoot, ".sandbox", "screenshots"),
        "*.png", SearchOption.AllDirectories).FirstOrDefault();
    if (coverSource is null) throw new Exception("没有封面测试源图");

    const long coverAppId = 8888888;
    var coverPath = CoverStore.PathFor(coverAppId);
    if (Directory.Exists(Path.GetDirectoryName(coverPath)))
    {
        // 不删除用户数据，只清理本测试 AppID 的旧封面。
        CoverStore.Delete(coverAppId);
    }

    if (!CoverStore.SaveCrop(coverSource, coverAppId, 0, 0, 1, 1))
        throw new Exception("自定义封面保存失败");
    if (!File.Exists(coverPath))
        throw new Exception("自定义封面文件不存在");
    if (coverPath.Contains(Path.Combine("data", "thumbs"), StringComparison.OrdinalIgnoreCase))
        throw new Exception("自定义封面错误地放在缩略图缓存目录");

    var coverInfo = new MagickImageInfo(coverPath);
    Console.WriteLine($"SMOKE 自定义封面尺寸 = {coverInfo.Width}x{coverInfo.Height}");
    if (coverInfo.Width != CoverStore.CoverWidth || coverInfo.Height != CoverStore.CoverHeight)
        throw new Exception("自定义封面尺寸不对");

    var coverPreview = CoverStore.LoadPreview(coverSource);
    if (coverPreview is null) throw new Exception("自定义封面源图预览失败");
    coverPreview.Preview.Dispose();

    // 没有任何有效游戏文件夹时，不能把自定义封面全部当成孤儿删掉。
    var orphanRoot = Path.Combine(AppConfig.DataRoot, ".sandbox", "cover-cleanup-empty");
    if (Directory.Exists(orphanRoot)) Directory.Delete(orphanRoot, true);
    Directory.CreateDirectory(Path.Combine(orphanRoot, "_重复"));
    CoverStore.CleanupOrphans(orphanRoot, Array.Empty<long>());
    var coverKept = File.Exists(coverPath);
    Console.WriteLine($"SMOKE 空相册不误删自定义封面 = {coverKept}");
    if (!coverKept) throw new Exception("空相册清理误删了自定义封面");
    Directory.Delete(orphanRoot, true);

    var clearThumbs = typeof(MainWindow).GetMethod(
        "OnClearThumbnailCache",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
    if (clearThumbs is null) throw new Exception("找不到缩略图缓存清理方法");
    clearThumbs.Invoke(window, new object?[] { null, new RoutedEventArgs() });
    Console.WriteLine($"SMOKE 清理缓存后封面仍存在 = {File.Exists(coverPath)}");
    if (!File.Exists(coverPath))
        throw new Exception("清理缩略图缓存误删了自定义封面");

    CoverStore.Delete(coverAppId);

    // 封面编辑器：加载源图 → 默认取景 → 保存。
    const long editorAppId = 8888887;
    var editorCoverPath = CoverStore.PathFor(editorAppId);
    CoverStore.Delete(editorAppId);
    var editor = new CoverEditorWindow(editorAppId, coverSource);
    editor.Show();
    Button? editorSave = null;
    for (var i = 0; i < 300; i++)
    {
        Dispatcher.UIThread.RunJobs();
        editorSave = editor.FindControl<Button>("SaveButton");
        if (editorSave?.IsEnabled == true) break;
        Thread.Sleep(20);
    }
    if (editorSave?.IsEnabled != true) throw new Exception("封面编辑器没有加载完成");
    editorSave.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    for (var i = 0; i < 300 && !File.Exists(editorCoverPath); i++)
    {
        Dispatcher.UIThread.RunJobs();
        Thread.Sleep(20);
    }
    Console.WriteLine($"SMOKE 封面编辑器保存 = {File.Exists(editorCoverPath)}");
    if (!File.Exists(editorCoverPath)) throw new Exception("封面编辑器保存失败");
    CoverStore.Delete(editorAppId);
}
finally
{
    try { if (File.Exists(avifPath)) File.Delete(avifPath); } catch { }
}

var navTools = window.FindControl<Button>("NavTools");
if (navTools is null) throw new Exception("找不到工具导航");
navTools.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
Dispatcher.UIThread.RunJobs();
var toolsView = window.FindControl<Grid>("ToolsView");
var toolStatus = window.FindControl<TextBlock>("ToolStatusText")?.Text;
Console.WriteLine($"SMOKE 工具页可见 = {toolsView?.IsVisible}, 状态 = {toolStatus}");
if (toolsView?.IsVisible != true || string.IsNullOrWhiteSpace(toolStatus))
    throw new Exception("工具页没有打开或没有状态提示");

var navSettings = window.FindControl<Button>("NavSettings");
navSettings?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
Dispatcher.UIThread.RunJobs();

var settingsView = window.FindControl<ScrollViewer>("SettingsView");
var galleryView = window.FindControl<Grid>("GalleryView");
var aboutSection = window.FindControl<Border>("AboutSection");
var aboutText = aboutSection?
    .GetVisualDescendants()
    .OfType<TextBlock>()
    .Select(t => t.Text ?? "")
    .ToList() ?? new List<string>();
var aboutOk = aboutText.Contains("关于") && aboutText.Contains("kllber") &&
              aboutText.Any(t => t.Contains("v0.1", StringComparison.Ordinal)) &&
              aboutText.Any(t => t.Contains("GitHub", StringComparison.Ordinal));
Console.WriteLine(
    $"SMOKE 设置页可见 = {settingsView?.IsVisible}, 相册页可见 = {galleryView?.IsVisible}, 关于模块 = {aboutOk}");
if (!aboutOk) throw new Exception("设置页关于模块缺少作者/版本/GitHub");

if (count <= 0) throw new Exception("相册没有读到任何数据");
if (settingsView?.IsVisible != true) throw new Exception("设置页切换失败");

// 开机自启动：默认开启；Linux Headless 下控件应禁用，Windows 发布版才可操作。
var autoStartCheck = window.FindControl<CheckBox>("AutoStartCheck");
var autoStartDefaultOn = autoStartCheck?.IsChecked == true;
var autoStartAvailabilityOk = autoStartCheck is not null &&
    autoStartCheck.IsEnabled == (AutoStartService.IsSupported && !AppConfig.IsDevelopment);
Console.WriteLine(
    $"SMOKE 开机自启动默认开启 = {autoStartDefaultOn}, 平台可用/禁用 = {autoStartAvailabilityOk}");
if (!autoStartDefaultOn || !autoStartAvailabilityOk)
    throw new Exception("开机自启动默认值或平台可用性不正确");

// 新版图标资源 + 用户数据导入/导出入口必须存在。
var iconPng = AssetLoader.Exists(
    new Uri("avares://ShotMerge.App/Assets/app-icon.png"));
var trayPng = AssetLoader.Exists(
    new Uri("avares://ShotMerge.App/Assets/tray.png"));
var windowIcon = window.Icon is not null;
var exportUserData = window.FindControl<Button>("ExportUserDataButton");
var importUserData = window.FindControl<Button>("ImportUserDataButton");
var userDataStatus = window.FindControl<TextBlock>("UserDataStatus");
var iconAndBackupOk = iconPng && trayPng && windowIcon &&
                      exportUserData is not null &&
                      importUserData is not null &&
                      userDataStatus is not null;
Console.WriteLine(
    $"SMOKE 图标资源 = {iconPng}/{trayPng}/窗口={windowIcon}, 用户数据入口 = " +
    $"{exportUserData is not null}/{importUserData is not null}");
if (!iconAndBackupOk) throw new Exception("图标资源或用户数据备份入口缺失");

// 设置自动保存（无保存按钮）冒烟：加载后直接应用，不改目录/端口。
var applySettings = typeof(MainWindow).GetMethod(
    "ApplySettingsFromFormAsync",
    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
if (applySettings is null) throw new Exception("找不到自动保存设置方法");
var applyTask = (Task)applySettings.Invoke(window, null)!;
for (var i = 0; i < 300 && !applyTask.IsCompleted; i++)
{
    Dispatcher.UIThread.RunJobs();
    Thread.Sleep(20);
}
Dispatcher.UIThread.RunJobs();
var settingsStatus = window.FindControl<TextBlock>("SettingsStatus")?.Text ?? "";
Console.WriteLine($"SMOKE 设置自动保存 = {settingsStatus}");
if (!settingsStatus.Contains("已自动保存", StringComparison.Ordinal))
    throw new Exception("设置没有自动保存");

// 点第一个游戏 → 游戏详情 → 打开第一张图
var firstGame = gallery?.ItemsSource?.Cast<GalleryItem>().FirstOrDefault();
if (firstGame is null) throw new Exception("没有游戏卡片");

// 封面选择窗口：默认最新在上，且排序按钮可在最新/最早之间切换。
var coverPicker = new CoverPickerWindow(firstGame);
coverPicker.Show();
Dispatcher.UIThread.RunJobs();
var pickerFilesField = typeof(CoverPickerWindow).GetField(
    "_files", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
var pickerLoadingField = typeof(CoverPickerWindow).GetField(
    "_loading", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
var pickerSortField = typeof(CoverPickerWindow).GetField(
    "_sortButton", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
var pickerFiles = pickerFilesField?.GetValue(coverPicker) as List<string>;
var pickerSort = pickerSortField?.GetValue(coverPicker) as Button;
if (pickerFiles is null || pickerSort is null) throw new Exception("封面选择窗口字段缺失");
for (var i = 0; i < 200 && (bool)(pickerLoadingField?.GetValue(coverPicker) ?? true); i++)
{
    Dispatcher.UIThread.RunJobs();
    Thread.Sleep(20);
}
var newestFirst = pickerFiles.Count == firstGame.Files.Count &&
    pickerFiles.Zip(pickerFiles.Skip(1), (a, b) =>
    {
        static DateTime T(string p) => ScreenshotName.TryParse(Path.GetFileName(p), out _, out var t) ? t : DateTime.MinValue;
        return T(a) >= T(b);
    }).All(x => x);
var sortLabelNewest = pickerSort.Content?.ToString() == "日期 ↓ 最新";
pickerSort.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
for (var i = 0; i < 200 && (bool)(pickerLoadingField?.GetValue(coverPicker) ?? true); i++)
{
    Dispatcher.UIThread.RunJobs();
    Thread.Sleep(20);
}
Dispatcher.UIThread.RunJobs();
var oldestFirst = pickerFiles.Count == firstGame.Files.Count &&
    pickerFiles.Zip(pickerFiles.Skip(1), (a, b) =>
    {
        static DateTime T(string p) => ScreenshotName.TryParse(Path.GetFileName(p), out _, out var t) ? t : DateTime.MaxValue;
        return T(a) <= T(b);
    }).All(x => x);
var sortLabelOldest = pickerSort.Content?.ToString() == "日期 ↑ 最早";
Console.WriteLine(
    $"SMOKE 封面选择排序 = {newestFirst && oldestFirst}, 默认按钮 = {sortLabelNewest}, 切换按钮 = {sortLabelOldest}");
if (!newestFirst || !oldestFirst || !sortLabelNewest || !sortLabelOldest)
    throw new Exception("封面选择排序/按钮不正确");
coverPicker.Close();
Dispatcher.UIThread.RunJobs();

var openGame = typeof(MainWindow).GetMethod(
    "OpenGameAsync",
    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
    binder: null,
    types: new[] { typeof(GalleryItem) },
    modifiers: null);
if (openGame is null) throw new Exception("找不到 OpenGameAsync");
var openTask = (Task)openGame.Invoke(window, new object[] { firstGame })!;
for (var i = 0; i < 300 && !openTask.IsCompleted; i++)
{
    Dispatcher.UIThread.RunJobs();
    Thread.Sleep(20);
}
Dispatcher.UIThread.RunJobs();

var screenshots = window.FindControl<ItemsControl>("ScreenshotItems");
var shotCount = screenshots?.ItemsSource?.Cast<object>().Count() ?? 0;
Console.WriteLine($"SMOKE 游戏内截图数 = {shotCount}");
if (shotCount <= 0) throw new Exception("游戏详情没有截图");

// 日期排序：默认最新在上；切换后最早在上；切换只重排，不重新加载缩略图。
var shotItems = screenshots?.ItemsSource?.Cast<ScreenshotItem>().ToList() ?? new();
var defaultDescending = shotItems
    .Select(s => s.Time)
    .Where(t => t != default)
    .Zip(shotItems.Select(s => s.Time).Where(t => t != default).Skip(1),
        (a, b) => a >= b)
    .All(ok => ok);
Console.WriteLine($"SMOKE 默认日期倒序 = {defaultDescending}");

var sortButton = window.FindControl<Button>("ScreenshotSortButton");
if (sortButton is null) throw new Exception("找不到日期排序按钮");

var thumbsBefore = shotItems.ToDictionary(s => s.Name, s => s.Thumb);
sortButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
Dispatcher.UIThread.RunJobs();
var ascendingItems = screenshots?.ItemsSource?.Cast<ScreenshotItem>().ToList() ?? new();
var ascending = ascendingItems
    .Select(s => s.Time)
    .Where(t => t != default)
    .Zip(ascendingItems.Select(s => s.Time).Where(t => t != default).Skip(1),
        (a, b) => a <= b)
    .All(ok => ok);
var thumbsSame = ascendingItems.All(s =>
    !thumbsBefore.TryGetValue(s.Name, out var old) || ReferenceEquals(old, s.Thumb));
Console.WriteLine(
    $"SMOKE 日期正序 = {ascending}, 缩略图对象保持 = {thumbsSame}, 当前游戏条目 = {ascendingItems.Count}");

if (!defaultDescending || !ascending || !thumbsSame)
    throw new Exception("日期排序或缩略图保持失败");

// 切回默认倒序，避免影响后续切换测试。
sortButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
Dispatcher.UIThread.RunJobs();

var galleryItemsControl = window.FindControl<ItemsControl>("GalleryItems");
var galleryPanel = galleryItemsControl?.ItemsPanelRoot as UniformGrid;
var galleryTiles = galleryItemsControl?
    .GetVisualDescendants()
    .OfType<Border>()
    .Where(b => b.Classes.Contains("tile"))
    .ToList() ?? new();
var galleryTileWidth = galleryTiles.FirstOrDefault()?.Bounds.Width ?? 0;
Console.WriteLine(
    $"SMOKE 相册列数 = {galleryPanel?.Columns}, 容器={galleryItemsControl?.Bounds.Width:F0}, " +
    $"卡片={galleryTileWidth:F0}, 截图列数 = {(screenshots?.ItemsPanelRoot as UniformGrid)?.Columns}");
if (galleryPanel is null || galleryPanel.Columns <= 0)
    throw new Exception("相册响应式列数未生效");
if (galleryTileWidth > 0 && galleryTileWidth < 200)
    throw new Exception("相册卡片过窄");

var shotPanel = screenshots?.ItemsPanelRoot as UniformGrid;
var shotTiles = screenshots?
    .GetVisualDescendants()
    .OfType<Border>()
    .Where(b => b.Classes.Contains("tile"))
    .ToList() ?? new();
var shotTileWidth = shotTiles.FirstOrDefault()?.Bounds.Width ?? 0;
Console.WriteLine(
    $"SMOKE 截图卡片：列数={shotPanel?.Columns}, 容器={screenshots?.Bounds.Width:F0}, 卡片={shotTileWidth:F0}");
if (shotPanel is null || shotPanel.Columns <= 0)
    throw new Exception("截图响应式列数未生效");
if (shotTileWidth > 0 && shotTileWidth < 160)
    throw new Exception("截图卡片过窄");

// 侧边栏状态面板（Linux 开发机没有 Steam 进程，应显示无游戏；次要机计数来自 devices.json）。
Thread.Sleep(400);
Dispatcher.UIThread.RunJobs();
var sidebarGame = window.FindControl<TextBlock>("SidebarGameText")?.Text;
var sidebarDevices = window.FindControl<TextBlock>("SidebarDeviceText")?.Text;
Console.WriteLine($"SMOKE 侧边栏：游戏={sidebarGame}；设备={sidebarDevices}");
if (string.IsNullOrWhiteSpace(sidebarGame) || string.IsNullOrWhiteSpace(sidebarDevices))
    throw new Exception("侧边栏状态面板未初始化");

var showViewer = typeof(MainWindow).GetMethod(
    "ShowViewerAsync",
    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
if (showViewer is null) throw new Exception("找不到 ShowViewerAsync");
var viewerTask = (Task)showViewer.Invoke(window, new object[] { 0 })!;
for (var i = 0; i < 300 && !viewerTask.IsCompleted; i++)
{
    Dispatcher.UIThread.RunJobs();
    Thread.Sleep(20);
}
Dispatcher.UIThread.RunJobs();

var viewer = window.FindControl<Grid>("ViewerOverlay");
var viewerImage = window.FindControl<Image>("ViewerImage");
Console.WriteLine($"SMOKE 看图页可见 = {viewer?.IsVisible}, 图片已加载 = {viewerImage?.Source is not null}");
if (viewer?.IsVisible != true || viewerImage?.Source is null) throw new Exception("看图失败");

// 模拟：第一个相册（300 张）缩略图还在加载时，立刻打开第二个相册。
var secondGame = gallery?.ItemsSource?.Cast<GalleryItem>().Skip(1).FirstOrDefault();
if (secondGame is not null)
{
    var before = DateTime.UtcNow;
    var secondTask = (Task)openGame.Invoke(window, new object[] { secondGame })!;
    Dispatcher.UIThread.RunJobs();

    var secondShots = window.FindControl<ItemsControl>("ScreenshotItems");
    var secondCount = secondShots?.ItemsSource?.Cast<object>().Count() ?? 0;
    Console.WriteLine(
        $"SMOKE 切换相册立即可见 = {secondCount} 张，用时 " +
        $"{(DateTime.UtcNow - before).TotalMilliseconds:F0}ms");

    if (secondCount != secondGame.Count)
        throw new Exception("切换后条目数不对");

    for (var i = 0; i < 150; i++)
    {
        Dispatcher.UIThread.RunJobs();
        Thread.Sleep(20);
    }

    var finalItems = secondShots?.ItemsSource?.Cast<ScreenshotItem>().ToList() ?? new();
    var allMatch = finalItems.All(s =>
        s.Name.StartsWith(secondGame.AppId + "_", StringComparison.Ordinal));

    Console.WriteLine(
        $"SMOKE 等待后仍为 {finalItems.Count} 张，全部属于当前游戏 = {allMatch}");

    if (finalItems.Count != secondCount || !allMatch)
        throw new Exception("切换后出现混相册/条目变化");
}

if (Environment.GetEnvironmentVariable("SHOTMERGE_TEST_RENAME") == "1")
{
    var renameGame = gallery?.ItemsSource?.Cast<GalleryItem>().FirstOrDefault();
    if (renameGame is null) throw new Exception("没有可重命名的游戏");

    var showRename = typeof(MainWindow).GetMethod(
        "ShowRename",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
    var saveRename = typeof(MainWindow).GetMethod(
        "OnRenameSave",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
    if (showRename is null || saveRename is null) throw new Exception("找不到重命名方法");

    showRename.Invoke(window, new object[] { renameGame });
    Dispatcher.UIThread.RunJobs();

    var renameBox = window.FindControl<TextBox>("RenameBox");
    if (renameBox is null) throw new Exception("找不到重命名输入框");
    renameBox.Text = "RenamedGame";

    saveRename.Invoke(window, new object?[] { null, new RoutedEventArgs() });

    var parent = Path.GetDirectoryName(renameGame.FolderPath)!;
    var expected = Path.Combine(parent, $"RenamedGame_{renameGame.AppId}");

    for (var i = 0; i < 120 && !Directory.Exists(expected); i++)
    {
        Dispatcher.UIThread.RunJobs();
        Thread.Sleep(50);
    }

    var renamed = Directory.Exists(expected) && !Directory.Exists(renameGame.FolderPath);
    Console.WriteLine($"SMOKE 重命名成功 = {renamed} -> {Path.GetFileName(expected)}");
    if (!renamed) throw new Exception("重命名失败");
    if (Directory.GetFiles(expected).Length != renameGame.Count)
        throw new Exception("重命名后文件数不对");
}

if (Environment.GetEnvironmentVariable("SHOTMERGE_TEST_AUTO") == "1")
{
    var autoRoot = Environment.GetEnvironmentVariable("SHOTMERGE_TEST_AUTO_ROOT")
                   ?? Path.Combine(AppConfig.DataRoot, ".sandbox", "autotest");

    if (Directory.Exists(autoRoot)) Directory.Delete(autoRoot, recursive: true);
    Directory.CreateDirectory(autoRoot);

    var existingFolder = Path.Combine(autoRoot, "Existing_4115450");
    Directory.CreateDirectory(existingFolder);

    using var autoCts = new CancellationTokenSource();
    using var auto = new HostAutoOrganizer(autoRoot);
    auto.Start(autoCts.Token);

    for (var i = 0; i < 20; i++)
    {
        File.WriteAllBytes(
            Path.Combine(autoRoot, $"4115450_2026110100{i % 60:00}{i % 60:00}_{i + 1}.png"),
            new byte[] { 1, 2, 3 });
    }

    for (var i = 0; i < 3; i++)
    {
        File.WriteAllBytes(
            Path.Combine(autoRoot, $"4348910_2026103121{i:00}00_{i + 1}.png"),
            new byte[] { 4, 5, 6 });
    }

    Thread.Sleep(8000);

    var topRemaining = Directory.GetFiles(autoRoot).Length;
    var existingCount = Directory.GetFiles(existingFolder).Length;
    var newFolder = Directory
        .GetDirectories(autoRoot)
        .FirstOrDefault(d => d.EndsWith("_4348910", StringComparison.Ordinal));
    var newCount = newFolder is null ? 0 : Directory.GetFiles(newFolder).Length;

    Console.WriteLine(
        $"SMOKE 自动整理：顶层剩余={topRemaining}，" +
        $"已有文件夹={existingCount}，新文件夹={newCount}");

    if (topRemaining != 0 || existingCount != 20 || newCount != 3)
        throw new Exception("自动整理结果不正确");

    autoCts.Cancel();
}

// 只等待“当前 AppID”：模拟 4115450 正在运行，4348910 应照常整理；
// 解除模拟后，4115450 也应整理。用来防止回退到“任何 Steam 游戏都阻塞”。
if (Environment.GetEnvironmentVariable("SHOTMERGE_TEST_AUTO") == "1")
{
    var specificRoot = Path.Combine(AppConfig.DataRoot, ".sandbox", "autotest-specific");
    if (Directory.Exists(specificRoot)) Directory.Delete(specificRoot, recursive: true);
    Directory.CreateDirectory(specificRoot);

    Environment.SetEnvironmentVariable("SHOTMERGE_TEST_GAME_RUNNING", "4115450");
    using var specificCts = new CancellationTokenSource();
    using var specificAuto = new HostAutoOrganizer(specificRoot);
    specificAuto.Start(specificCts.Token);
    // 等 FileSystemWatcher 完全就绪，避免测试自己创建文件太快导致漏事件。
    Thread.Sleep(800);

    for (var i = 0; i < 5; i++)
        File.WriteAllBytes(
            Path.Combine(specificRoot, $"4115450_2026110200{i:00}00_{i + 1}.png"),
            new byte[] { 7, 8, 9 });
    for (var i = 0; i < 2; i++)
        File.WriteAllBytes(
            Path.Combine(specificRoot, $"4348910_2026110200{i:00}00_{i + 1}.png"),
            new byte[] { 10, 11, 12 });

    Thread.Sleep(5000);

    var specificTop = Directory.GetFiles(specificRoot).Length;
    var otherFolder = Directory
        .GetDirectories(specificRoot)
        .FirstOrDefault(d => d.EndsWith("_4348910", StringComparison.Ordinal));
    var otherCount = otherFolder is null ? 0 : Directory.GetFiles(otherFolder).Length;
    Console.WriteLine(
        $"SMOKE 只等待当前游戏：模拟运行=4115450，顶层剩余={specificTop}，" +
        $"4348910 已整理={otherCount}");

    Environment.SetEnvironmentVariable("SHOTMERGE_TEST_GAME_RUNNING", null);
    Thread.Sleep(5000);

    var afterTop = Directory.GetFiles(specificRoot).Length;
    var ownFolder = Directory
        .GetDirectories(specificRoot)
        .FirstOrDefault(d => d.EndsWith("_4115450", StringComparison.Ordinal));
    var ownCount = ownFolder is null ? 0 : Directory.GetFiles(ownFolder).Length;
    Console.WriteLine(
        $"SMOKE 解除模拟后：顶层剩余={afterTop}，4115450 已整理={ownCount}");

    if (specificTop != 5 || otherCount != 2 || afterTop != 0 || ownCount != 5)
        throw new Exception("只等待当前游戏/解除后整理失败");

    specificCts.Cancel();
}

var navTransfer = window.FindControl<Button>("NavTransfer");
navTransfer?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
Dispatcher.UIThread.RunJobs();

var transferView = window.FindControl<Grid>("TransferView");
Console.WriteLine($"SMOKE 传输页可见 = {transferView?.IsVisible}");
if (transferView?.IsVisible != true) throw new Exception("传输页切换失败");

var transferStack = transferView?
    .GetVisualDescendants()
    .OfType<ScrollViewer>()
    .FirstOrDefault()?
    .Content as StackPanel;
var transferCard = transferStack?
    .GetVisualDescendants()
    .OfType<Border>()
    .FirstOrDefault(b => b.Classes.Contains("card"));
Console.WriteLine(
    $"SMOKE 传输页宽度：容器={transferStack?.Bounds.Width:F0}, 卡片={transferCard?.Bounds.Width:F0}");
if (transferStack is null || transferCard is null ||
    transferStack.Bounds.Width < 500 || transferCard.Bounds.Width < transferStack.Bounds.Width * 0.9)
{
    throw new Exception("传输页卡片没有铺满");
}

var transferDone = window.FindControl<ItemsControl>("TransferDoneItems");
var transferDoneCount = transferDone?.ItemsSource?.Cast<object>().Count() ?? 0;
Console.WriteLine($"SMOKE 传输完成记录 = {transferDoneCount}");
if (Environment.GetEnvironmentVariable("SHOTMERGE_TEST_AUTO") == "1" && transferDoneCount == 0)
    throw new Exception("传输页没有记录自动整理");

var navDevices = window.FindControl<Button>("NavDevices");
navDevices?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
Dispatcher.UIThread.RunJobs();

var devicesView = window.FindControl<Grid>("DevicesView");
var devicesStack = devicesView?
    .GetVisualDescendants()
    .OfType<ScrollViewer>()
    .FirstOrDefault()?
    .Content as StackPanel;
var devicesCard = devicesStack?
    .GetVisualDescendants()
    .OfType<Border>()
    .FirstOrDefault(b => b.Classes.Contains("card"));
Console.WriteLine(
    $"SMOKE 连接页宽度：容器={devicesStack?.Bounds.Width:F0}, 卡片={devicesCard?.Bounds.Width:F0}");
if (devicesStack is null || devicesCard is null ||
    devicesStack.Bounds.Width < 500 || devicesCard.Bounds.Width < devicesStack.Bounds.Width * 0.9)
{
    throw new Exception("连接页卡片没有铺满");
}

var mainSummary = window.FindControl<TextBlock>("MainDeviceSummary");
var devicesList = window.FindControl<ItemsControl>("DevicesItems");
var devicesCount = devicesList?.ItemsSource?.Cast<object>().Count() ?? 0;

Console.WriteLine(
    $"SMOKE 连接页可见 = {devicesView?.IsVisible}, 连接卡片数 = {devicesCount}, " +
    $"主要机器 = {mainSummary?.Text}");

if (devicesView?.IsVisible != true) throw new Exception("连接页切换失败");

Console.WriteLine("SMOKE OK");
