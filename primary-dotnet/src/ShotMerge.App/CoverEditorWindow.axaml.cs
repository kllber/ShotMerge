using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ShotMerge.Server;

namespace ShotMerge.App;

public partial class CoverEditorWindow : Window
{
    private const double ViewW = 480;
    private const double ViewH = 306;
    private const double PreviewW = 240;
    private const double PreviewH = 153;

    private readonly long _appId;
    private readonly string _sourcePath;
    private Bitmap? _bitmap;
    private int _sourceWidth;
    private int _sourceHeight;

    private double _baseScale;
    private double _scale;
    private double _zoom = 1;
    private double _offsetX;
    private double _offsetY;

    private bool _dragging;
    private Point _dragStart;
    private double _dragStartX;
    private double _dragStartY;

    private bool _ready;
    private bool _updatingSlider;

    // 供 Avalonia XAML 运行时加载器识别；实际使用时走带参数的构造函数。
    public CoverEditorWindow() : this(0, string.Empty) { }

    public CoverEditorWindow(long appId, string sourcePath)
    {
        _appId = appId;
        _sourcePath = sourcePath;

        InitializeComponent();
        Icon = AppIcons.Window;
        SourceText.Text = Path.GetFileName(sourcePath);
        Opened += (_, _) => _ = LoadSourceAsync();
        Closed += (_, _) => DisposeBitmap();
    }

    private async Task LoadSourceAsync()
    {
        EditorStatus.Text = "正在加载图片…";
        SaveButton.IsEnabled = false;

        var data = await Task.Run(() => CoverStore.LoadPreview(_sourcePath));
        if (data is null)
        {
            EditorStatus.Text = "无法读取这张图片。";
            return;
        }

        _bitmap = data.Preview;
        _sourceWidth = data.SourceWidth;
        _sourceHeight = data.SourceHeight;
        SourceImage.Source = _bitmap;
        PreviewImage.Source = _bitmap;

        _baseScale = Math.Max(ViewW / _sourceWidth, ViewH / _sourceHeight);
        _scale = _baseScale;
        _zoom = 1;
        _offsetX = (ViewW - _sourceWidth * _scale) / 2;
        _offsetY = (ViewH - _sourceHeight * _scale) / 2;

        _ready = true;
        SaveButton.IsEnabled = true;
        EditorStatus.Text = $"原图 {_sourceWidth} × {_sourceHeight}，输出 {CoverStore.CoverWidth} × {CoverStore.CoverHeight}。";
        SetSliderValue(1);
        ApplyLayout();
    }

    private void ApplyLayout()
    {
        if (!_ready) return;

        var displayedW = _sourceWidth * _scale;
        var displayedH = _sourceHeight * _scale;

        _offsetX = ClampOffset(_offsetX, displayedW, ViewW);
        _offsetY = ClampOffset(_offsetY, displayedH, ViewH);

        SourceImage.Width = displayedW;
        SourceImage.Height = displayedH;
        Canvas.SetLeft(SourceImage, _offsetX);
        Canvas.SetTop(SourceImage, _offsetY);

        // 右侧预览与左侧取景完全同比例；只改变显示尺寸，不重新裁切。
        var previewScale = PreviewW / ViewW;
        PreviewImage.Width = displayedW * previewScale;
        PreviewImage.Height = displayedH * previewScale;
        Canvas.SetLeft(PreviewImage, _offsetX * previewScale);
        Canvas.SetTop(PreviewImage, _offsetY * previewScale);
    }

    private static double ClampOffset(double offset, double displayed, double viewport)
    {
        if (displayed <= viewport) return (viewport - displayed) / 2;
        return Math.Clamp(offset, viewport - displayed, 0);
    }

    private void SetZoom(double zoom, bool keepCenter = true)
    {
        if (!_ready) return;

        zoom = Math.Clamp(zoom, 1, 4);
        var oldScale = _scale;
        var newScale = _baseScale * zoom;
        if (oldScale <= 0) return;

        if (keepCenter)
        {
            var cx = ViewW / 2;
            var cy = ViewH / 2;
            _offsetX = cx - (cx - _offsetX) * (newScale / oldScale);
            _offsetY = cy - (cy - _offsetY) * (newScale / oldScale);
        }

        _zoom = zoom;
        _scale = newScale;
        ApplyLayout();
        SetSliderValue(zoom);
    }

    private void SetSliderValue(double value)
    {
        if (Math.Abs(ZoomSlider.Value - value) < 0.001) return;
        _updatingSlider = true;
        ZoomSlider.Value = value;
        _updatingSlider = false;
    }

    private void OnZoomSliderChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_updatingSlider || !_ready) return;
        SetZoom(e.NewValue);
    }

    private void OnViewportPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_ready) return;
        if (!e.GetCurrentPoint(Viewport).Properties.IsLeftButtonPressed) return;

        _dragging = true;
        _dragStart = e.GetPosition(Viewport);
        _dragStartX = _offsetX;
        _dragStartY = _offsetY;
        e.Pointer.Capture(Viewport);
        e.Handled = true;
    }

    private void OnViewportPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragging || !_ready) return;

        var pos = e.GetPosition(Viewport);
        _offsetX = _dragStartX + (pos.X - _dragStart.X);
        _offsetY = _dragStartY + (pos.Y - _dragStart.Y);
        ApplyLayout();
        e.Handled = true;
    }

    private void OnViewportPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnViewportWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!_ready) return;
        var factor = Math.Pow(1.14, e.Delta.Y);
        SetZoom(_zoom * factor);
        e.Handled = true;
    }

    private void OnReset(object? sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _scale = _baseScale;
        _zoom = 1;
        _offsetX = (ViewW - _sourceWidth * _scale) / 2;
        _offsetY = (ViewH - _sourceHeight * _scale) / 2;
        SetSliderValue(1);
        ApplyLayout();
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

    private async void OnSave(object? sender, RoutedEventArgs e)
    {
        if (!_ready || _sourceWidth <= 0 || _sourceHeight <= 0) return;

        var sx = (-_offsetX) / (_scale * _sourceWidth);
        var sy = (-_offsetY) / (_scale * _sourceHeight);
        var sw = ViewW / (_scale * _sourceWidth);
        var sh = ViewH / (_scale * _sourceHeight);

        sx = Math.Clamp(sx, 0, 1);
        sy = Math.Clamp(sy, 0, 1);
        sw = Math.Clamp(sw, 1.0 / _sourceWidth, 1 - sx);
        sh = Math.Clamp(sh, 1.0 / _sourceHeight, 1 - sy);

        SaveButton.IsEnabled = false;
        EditorStatus.Text = "正在生成封面…";
        var ok = await Task.Run(() => CoverStore.SaveCrop(_sourcePath, _appId, sx, sy, sw, sh));
        if (ok)
        {
            Close(true);
            return;
        }

        SaveButton.IsEnabled = true;
        EditorStatus.Text = "保存失败，请换一张图或检查磁盘权限。";
    }

    private void DisposeBitmap()
    {
        var bitmap = _bitmap;
        _bitmap = null;
        if (bitmap is null) return;

        _ = Task.Delay(TimeSpan.FromSeconds(2)).ContinueWith(_ =>
        {
            try { Dispatcher.UIThread.Post(bitmap.Dispose); }
            catch { try { bitmap.Dispose(); } catch { } }
        });
    }
}
