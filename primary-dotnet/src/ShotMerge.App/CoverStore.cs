using System;
using System.IO;
using Avalonia.Media.Imaging;
using ImageMagick;
using ShotMerge.Core;
using ShotMerge.Server;

namespace ShotMerge.App;

public sealed record CoverSourceData(Bitmap Preview, int SourceWidth, int SourceHeight);

/// <summary>
/// 自定义相册封面。存放在 data/covers/，是用户数据，不是可清理缩略图缓存。
/// 原图/原始截图不改动；只生成一张 480x306 PNG 封面。
/// </summary>
public static class CoverStore
{
    public const int CoverWidth = 480;
    public const int CoverHeight = 306;

    public static string DirectoryPath =>
        Path.Combine(AppConfig.DataRoot, "data", "covers");

    public static string PathFor(long appId) =>
        Path.Combine(DirectoryPath, $"{appId}.png");

    public static bool Exists(long appId) => File.Exists(PathFor(appId));

    public static string? Find(long appId) =>
        Exists(appId) ? PathFor(appId) : null;

    public static (int Count, long Bytes) GetStats()
    {
        if (!Directory.Exists(DirectoryPath)) return (0, 0);

        var files = System.IO.Directory.EnumerateFiles(DirectoryPath, "*", SearchOption.TopDirectoryOnly);
        var count = 0;
        long bytes = 0;
        foreach (var file in files)
        {
            count++;
            try { bytes += new FileInfo(file).Length; } catch { }
        }
        return (count, bytes);
    }

    public static void Delete(long appId)
    {
        try
        {
            var path = PathFor(appId);
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    /// <summary>
    /// 只清理“游戏文件夹已经不存在”的封面。缩略图缓存清理不会调用这里。
    /// </summary>
    public static void CleanupOrphans(string screenshotRoot, IEnumerable<long> knownAppIds)
    {
        if (!Directory.Exists(DirectoryPath) || !Directory.Exists(screenshotRoot)) return;

        List<string> directories;
        try { directories = System.IO.Directory.EnumerateDirectories(screenshotRoot).ToList(); }
        catch { return; }

        // 目录暂时不可读/为空（例如 OneDrive 尚未同步）时不要清空所有封面。
        if (directories.Count == 0) return;

        var existing = new HashSet<long>();
        foreach (var dir in directories)
        {
            if (Naming.TryParseAppId(Path.GetFileName(dir), out var appId))
                existing.Add(appId);
        }

        // 保留当前相册能读到的 AppID，防止极端情况下误删。
        foreach (var appId in knownAppIds) existing.Add(appId);

        // 如果当前一个有效游戏文件夹都找不到（例如 OneDrive 暂时未同步，
        // 目录里只剩 _重复/_冲突），不要把所有自定义封面当成孤儿删掉。
        if (existing.Count == 0) return;

        foreach (var file in System.IO.Directory.EnumerateFiles(DirectoryPath, "*.png"))
        {
            if (!long.TryParse(Path.GetFileNameWithoutExtension(file), out var appId))
                continue;

            if (existing.Contains(appId)) continue;

            try { File.Delete(file); } catch { }
        }
    }

    /// <summary>
    /// 为编辑器加载预览。AutoOrient 后再转 PNG；AVIF 走 HDR 预览转换。
    /// 返回的 Preview 最长边不超过 1600，SourceWidth/Height 是原图尺寸。
    /// </summary>
    public static CoverSourceData? LoadPreview(string sourcePath)
    {
        try
        {
            using var image = new MagickImage(sourcePath);
            image.AutoOrient();

            var sourceWidth = (int)image.Width;
            var sourceHeight = (int)image.Height;
            if (sourceWidth <= 0 || sourceHeight <= 0) return null;

            if (image.Width > 1600)
            {
                var height = Math.Max(1, (int)Math.Round(
                    image.Height * (1600.0 / image.Width)));
                image.Resize(new MagickGeometry(1600, (uint)height)
                {
                    IgnoreAspectRatio = true,
                });
            }

            if (HdrImageDecoder.IsAvif(sourcePath))
            {
                image.ColorSpace = ColorSpace.sRGB;
                image.AutoLevel();
            }

            image.Depth = 8;
            image.Strip();

            using var ms = new MemoryStream();
            image.Format = MagickFormat.Png;
            image.Write(ms);
            ms.Position = 0;

            // Headless/某些尺寸下 DecodeToWidth 对“目标宽度=源宽度”的处理不稳定，
            // 这里目标宽度取小 1 像素，实际显示几乎无差别。
            var previewWidth = Math.Max(1, Math.Min(1600, (int)image.Width) - 1);
            var preview = Bitmap.DecodeToWidth(ms, previewWidth);
            return new CoverSourceData(preview, sourceWidth, sourceHeight);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"加载封面源失败：{sourcePath} {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 按编辑器里的归一化裁切框（0..1）生成封面 PNG。
    /// 用 Magick 从原图裁切并缩放到固定比例，避免 UI 拉伸/取景错位。
    /// </summary>
    public static bool SaveCrop(
        string sourcePath,
        long appId,
        double sx,
        double sy,
        double sw,
        double sh)
    {
        try
        {
            using var image = new MagickImage(sourcePath);
            image.AutoOrient();

            var imageW = (int)image.Width;
            var imageH = (int)image.Height;
            if (imageW <= 0 || imageH <= 0) return false;

            sx = Math.Clamp(sx, 0, 1);
            sy = Math.Clamp(sy, 0, 1);
            sw = Math.Clamp(sw, 1.0 / imageW, 1 - sx);
            sh = Math.Clamp(sh, 1.0 / imageH, 1 - sy);

            var x = (int)Math.Round(sx * imageW);
            var y = (int)Math.Round(sy * imageH);
            var w = Math.Max(1, (int)Math.Round(sw * imageW));
            var h = Math.Max(1, (int)Math.Round(sh * imageH));

            if (x + w > imageW) w = imageW - x;
            if (y + h > imageH) h = imageH - y;
            if (w <= 0 || h <= 0) return false;

            image.Crop(new MagickGeometry(x, y, (uint)w, (uint)h));

            if (HdrImageDecoder.IsAvif(sourcePath))
            {
                image.ColorSpace = ColorSpace.sRGB;
                image.AutoLevel();
            }

            image.Depth = 8;
            image.Resize(new MagickGeometry(CoverWidth, CoverHeight)
            {
                IgnoreAspectRatio = true,
            });
            image.Strip();

            var target = PathFor(appId);
            var dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);

            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                image.Format = MagickFormat.Png;
                image.Write(temp);
                File.Move(temp, target, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }

            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"保存封面失败：{sourcePath} {ex.Message}");
            return false;
        }
    }
}
