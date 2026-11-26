using System;
using System.IO;
using System.Threading;
using Avalonia.Media.Imaging;
using ImageMagick;
using ShotMerge.Server;

namespace ShotMerge.App;

/// <summary>
/// AVIF/HDR 截图解码。
///
/// Avalonia 11 使用的 SkiaSharp 2 不支持 AVIF，所以这里只在
/// “第一次打开缩略图/大图”时用 Magick.NET 解码成 SDR PNG 缓存；
/// 之后直接读缓存。不预解码、不在后台持续扫描。
/// </summary>
internal static class HdrImageDecoder
{
    // AVIF 解码/HDR 转换比普通 PNG 重，限制同时解码数量，避免批量相册瞬间吃满 CPU/内存。
    private static readonly SemaphoreSlim DecodeLock = new(2, 2);

    public static bool IsAvif(string path) =>
        string.Equals(Path.GetExtension(path), ".avif", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 解码 AVIF 到指定宽度，并写入 PNG 缓存。返回 Avalonia Bitmap。
    /// 失败返回 null，由调用方按普通缩略图失败处理；不会影响其他图片。
    /// </summary>
    public static Bitmap? LoadThumbnail(string sourcePath, int width, string? cachePath)
    {
        if (TryDecodeCached(cachePath, width) is { } cached)
            return cached;

        DecodeLock.Wait();
        try
        {
            // 等锁期间可能已被另一个任务生成。
            if (TryDecodeCached(cachePath, width) is { } cachedInside)
                return cachedInside;

            using var image = new MagickImage(sourcePath);
            image.AutoOrient();

            if (image.Width != width)
            {
                var height = Math.Max(1, (int)Math.Round(
                    image.Height * (width / (double)image.Width)));
                image.Resize(new MagickGeometry((uint)width, (uint)height)
                {
                    // 用计算好的高度精确缩放到目标宽度；避免 ImageMagick 为保持比例
                    // 把宽度调成 359，导致 Avalonia 再放大时出现尺寸异常。
                    IgnoreAspectRatio = true,
                });
            }

            // HDR AVIF 可能是 10/12-bit / PQ；先转 sRGB，再做一次轻度自动色阶，
            // 最后输出 8-bit PNG 给 Avalonia。不是专业色彩管理，但能正常预览。
            image.ColorSpace = ColorSpace.sRGB;
            image.AutoLevel();
            image.Depth = 8;
            image.Strip();

            if (cachePath is not null)
            {
                var dir = Path.GetDirectoryName(cachePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                var temp = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    image.Format = MagickFormat.Png;
                    image.Write(temp);
                    File.Move(temp, cachePath, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                }

                return DecodeCached(cachePath, width);
            }

            using var ms = new MemoryStream();
            image.Format = MagickFormat.Png;
            image.Write(ms);
            ms.Position = 0;
            return Bitmap.DecodeToWidth(ms, width);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"AVIF 解码失败：{sourcePath} {ex.Message}");
            return null;
        }
        finally
        {
            DecodeLock.Release();
        }
    }

    private static Bitmap? TryDecodeCached(string? path, int width)
    {
        if (path is null || !File.Exists(path)) return null;
        try
        {
            return DecodeCached(path, width);
        }
        catch
        {
            try { File.Delete(path); } catch { }
            return null;
        }
    }

    private static Bitmap? DecodeCached(string path, int width)
    {
        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: false);
        return Bitmap.DecodeToWidth(stream, width);
    }
}
