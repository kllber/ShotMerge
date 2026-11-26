using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ShotMerge.Core;

namespace ShotMerge.App;

/// <summary>
/// 从当前游戏相册里选一张图。只读取该游戏的 Files，不会串到别的游戏。
/// </summary>
public sealed class CoverPickerWindow : Window
{
    private readonly GalleryItem _game;
    private readonly WrapPanel _panel = new()
    {
        Orientation = Orientation.Horizontal,
        Margin = new Thickness(0, 10, 0, 10),
    };
    private readonly TextBlock _status = new()
    {
        FontSize = 12,
        Foreground = new SolidColorBrush(Color.Parse("#8A93A3")),
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Button _moreButton = new()
    {
        Content = "加载更多",
        Padding = new Thickness(14, 7, 14, 7),
        Margin = new Thickness(10, 0, 0, 0),
    };
    private readonly Button _sortButton = new()
    {
        Content = "日期 ↓ 最新",
        Padding = new Thickness(14, 7, 14, 7),
        Margin = new Thickness(10, 0, 0, 0),
    };
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Bitmap> _bitmaps = new();
    private readonly List<string> _files;
    private int _next;
    private bool _sortDescending = true;
    private bool _loading;
    private bool _closed;

    public CoverPickerWindow(GalleryItem game)
    {
        _game = game;
        // GalleryItem.Files 来自 GalleryScanner，默认是旧图在前；这里按相册默认改为新图在前。
        _files = SortFiles(game.Files, descending: true);

        Title = "选择相册封面";
        Icon = AppIcons.Window;
        Width = 920;
        Height = 640;
        MinWidth = 700;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.Parse("#0E1014"));

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Margin = new Thickness(22),
        };

        var header = new StackPanel { Spacing = 4 };
        header.Children.Add(new TextBlock
        {
            Text = $"选择封面 · {game.Title}",
            FontSize = 22,
            FontWeight = FontWeight.Bold,
            Foreground = new SolidColorBrush(Color.Parse("#F2F5FA")),
        });
        header.Children.Add(new TextBlock
        {
            Text = "从当前游戏相册选择一张图；选择后还可以拖拽/缩放调整取景。",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#8A93A3")),
        });
        root.Children.Add(header);

        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = _panel,
            Margin = new Thickness(0, 12, 0, 12),
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        footer.Children.Add(_status);

        var footerButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        _moreButton.Click += async (_, _) => await LoadNextBatchAsync();
        _sortButton.Click += async (_, _) => await ToggleSortAsync();
        var cancel = new Button { Content = "取消", Padding = new Thickness(18, 8, 18, 8) };
        cancel.Click += (_, _) => Close(null);
        footerButtons.Children.Add(_sortButton);
        footerButtons.Children.Add(_moreButton);
        footerButtons.Children.Add(cancel);
        Grid.SetColumn(footerButtons, 1);
        footer.Children.Add(footerButtons);

        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
        Opened += (_, _) => _ = LoadNextBatchAsync();
        Closed += (_, _) =>
        {
            _closed = true;
            _cts.Cancel();
            DisposeLoadedBitmaps();
        };
    }

    private static DateTime ScreenshotTime(string path) =>
        ScreenshotName.TryParse(Path.GetFileName(path), out _, out var timestamp)
            ? timestamp
            : default;

    private static List<string> SortFiles(IEnumerable<string> files, bool descending)
    {
        var items = files
            .Select(path => (Path: path, Time: ScreenshotTime(path)))
            .ToList();

        return (descending
                ? items.OrderByDescending(x => x.Time == default ? DateTime.MinValue : x.Time)
                : items.OrderBy(x => x.Time == default ? DateTime.MaxValue : x.Time))
            .ThenBy(x => Path.GetFileName(x.Path), StringComparer.Ordinal)
            .Select(x => x.Path)
            .ToList();
    }

    private async Task ToggleSortAsync()
    {
        if (_loading || _closed || _files.Count == 0) return;

        _sortDescending = !_sortDescending;
        _sortButton.Content = _sortDescending ? "日期 ↓ 最新" : "日期 ↑ 最早";
        _files.Clear();
        _files.AddRange(SortFiles(_game.Files, _sortDescending));

        // 旧图片从视觉树移除后延迟释放，避免渲染器仍持有上一帧导致崩溃。
        DisposeLoadedBitmaps();
        _panel.Children.Clear();
        _next = 0;
        _moreButton.IsVisible = true;
        _status.Text = "";
        await LoadNextBatchAsync();
    }

    private void DisposeLoadedBitmaps()
    {
        var bitmaps = _bitmaps.ToList();
        _bitmaps.Clear();
        foreach (var bitmap in bitmaps)
            DisposeBitmapLater(bitmap);
    }

    private static void DisposeBitmapLater(Bitmap bitmap)
    {
        _ = Task.Delay(TimeSpan.FromSeconds(2)).ContinueWith(_ =>
        {
            try { Dispatcher.UIThread.Post(bitmap.Dispose); }
            catch { try { bitmap.Dispose(); } catch { } }
        });
    }

    private async Task LoadNextBatchAsync()
    {
        if (_loading || _closed) return;
        if (_files.Count == 0)
        {
            _status.Text = "当前游戏没有可用的截图。";
            _moreButton.IsVisible = false;
            _sortButton.IsEnabled = false;
            return;
        }

        _loading = true;
        _moreButton.IsEnabled = false;
        _sortButton.IsEnabled = false;
        try
        {
            var batch = _files.Skip(_next).Take(40).ToList();
            _next += batch.Count;
            _status.Text = $"正在加载缩略图… {_next}/{_files.Count}";

            var slots = new List<(Border Border, Image Image, string Path)>();
            foreach (var path in batch)
            {
                var image = new Image { Stretch = Stretch.UniformToFill };
                var border = new Border
                {
                    Width = 180,
                    Height = 120,
                    Margin = new Thickness(0, 0, 10, 10),
                    CornerRadius = new CornerRadius(10),
                    ClipToBounds = true,
                    Background = new SolidColorBrush(Color.Parse("#1B1F27")),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = image,
                };
                border.PointerPressed += (_, e) =>
                {
                    if (e.GetCurrentPoint(border).Properties.IsLeftButtonPressed)
                    {
                        e.Handled = true;
                        Close(path);
                    }
                };
                ToolTip.SetTip(border, Path.GetFileName(path));
                _panel.Children.Add(border);
                slots.Add((border, image, path));
            }

            using var gate = new SemaphoreSlim(4, 4);
            var tasks = slots.Select(async slot =>
            {
                await gate.WaitAsync(_cts.Token);
                try
                {
                    var bitmap = await Task.Run(
                        () => MainWindow.LoadThumbnail(slot.Path, 180),
                        _cts.Token);

                    if (_closed || _cts.IsCancellationRequested)
                    {
                        bitmap.Dispose();
                        return;
                    }

                    _bitmaps.Add(bitmap);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!_closed) slot.Image.Source = bitmap;
                    });
                }
                catch (OperationCanceledException) { }
                catch { }
                finally
                {
                    gate.Release();
                }
            }).ToList();

            await Task.WhenAll(tasks);

            _status.Text = _next < _files.Count
                ? $"已加载 {_next}/{_files.Count} 张，可点“加载更多”。"
                : $"共 {_files.Count} 张。";
            _moreButton.IsVisible = _next < _files.Count;
        }
        catch (OperationCanceledException) { }
        finally
        {
            _loading = false;
            _moreButton.IsEnabled = true;
            _sortButton.IsEnabled = !_closed;
        }
    }
}
