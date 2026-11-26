using Avalonia.Media.Imaging;
using ImageMagick;
using ShotMerge.Core;

namespace ShotMerge.Secondary;

public sealed class AlbumFile
{
    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
    public long AppId { get; init; }
    public long Size { get; init; }
    public DateTime LastWriteUtc { get; init; }
    public DateTime TakenAt { get; init; }
}

/// <summary>
/// 本机副本相册的扫描/缩略图。只在用户打开相册页时调用；
/// 不启动常驻 HTTP 服务，也不在后台预加载图片。
/// </summary>
public static class LocalAlbum
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".avif",
        ".jxr", ".jxl", ".exr", ".hdr",
    };

    public static IReadOnlyList<AlbumFile> Scan(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return Array.Empty<AlbumFile>();

        var result = new List<AlbumFile>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(path);
                if (!ImageExtensions.Contains(Path.GetExtension(name))) continue;
                if (!ScreenshotName.TryParse(name, out var appId, out var takenAt)) continue;
                try
                {
                    var info = new FileInfo(path);
                    result.Add(new AlbumFile
                    {
                        Path = Path.GetFullPath(path),
                        Name = name,
                        AppId = appId,
                        Size = info.Length,
                        LastWriteUtc = info.LastWriteTimeUtc,
                        // 相册必须按截图文件名里的拍摄时间排序，而不是按复制/写入文件的时间。
                        TakenAt = takenAt == default ? info.LastWriteTimeUtc : takenAt,
                    });
                }
                catch
                {
                    // 扫描期间文件被移动/删除，忽略。
                }
            }
        }
        catch (Exception ex)
        {
            SecondaryLog.Warn("扫描本机相册失败：" + ex.Message);
        }

        // 新图在上、老图在下；同一时间戳再按文件名稳定排序。
        return result
            .OrderByDescending(x => x.TakenAt)
            .ThenByDescending(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static Task<Bitmap?> LoadThumbnailAsync(
        string path,
        int maxWidth,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var width = Math.Clamp(maxWidth, 64, 1600);
                var height = Math.Max(64, (int)Math.Round(width * 0.75));
                var readSettings = new MagickReadSettings
                {
                    Width = (uint)width,
                    Height = (uint)height,
                };
                using var image = new MagickImage(path, readSettings);
                image.AutoOrient();
                image.Thumbnail(new MagickGeometry((uint)width, (uint)height)
                {
                    IgnoreAspectRatio = false,
                });
                image.Format = MagickFormat.Png32;
                using var stream = new MemoryStream();
                image.Write(stream);
                stream.Position = 0;
                return Bitmap.DecodeToWidth(stream, width);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                SecondaryLog.Warn($"加载相册缩略图失败：{Path.GetFileName(path)}: {ex.Message}");
                return null;
            }
        }, ct);
    }
}
