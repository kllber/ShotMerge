using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;

namespace ShotMerge.Secondary;

public partial class ImagePreviewWindow : Window
{
    private readonly string _path;
    private CancellationTokenSource? _cts;
    private Bitmap? _bitmap;

    public ImagePreviewWindow() : this("", "")
    {
    }

    public ImagePreviewWindow(string path, string name)
    {
        InitializeComponent();
        _path = path;
        PreviewName.Text = name;
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        _cts = new CancellationTokenSource();
        try
        {
            _bitmap = await LocalAlbum.LoadThumbnailAsync(_path, 1600, _cts.Token);
            if (_bitmap is null)
            {
                PreviewError.Text = "无法预览此图片格式";
                return;
            }
            PreviewImage.Source = _bitmap;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            PreviewError.Text = "加载失败：" + ex.Message;
        }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    private void OnClosed(object? sender, EventArgs e)
    {
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;
        PreviewImage.Source = null;
        _bitmap?.Dispose();
        _bitmap = null;
    }
}
