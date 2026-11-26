using System.IO.Compression;
using System.Text.Json;
using ShotMerge.Core;
using ShotMerge.Server;

namespace ShotMerge.App;

internal sealed record UserDataImportResult(bool Ok, string Message);

/// <summary>
/// 用户数据备份。导出为一个名为“SM用户数据”的单文件，内部是 ZIP 目录结构。
/// 只包含软件设置和用户数据，不包含截图原图、缩略图缓存和日志。
/// </summary>
internal static class UserDataBackup
{
    public const string ArchiveName = "SM用户数据";

    private const long MaxImportBytes = 4L * 1024 * 1024 * 1024;
    private const int MaxEntries = 20000;

    private static readonly string[] WorkFiles =
    {
        "exclusions.json",
        "index.json",
        "sources.json",
        "devices.json",
    };

    public static async Task ExportAsync(string targetPath, CancellationToken ct)
    {
        // 确保 config/app.json 与当前内存设置一致。
        SettingsStore.Save(AppConfig.Settings);

        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var temp = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var fs = new FileStream(
                temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                await AddFileAsync(zip, SettingsStore.ConfigPath, "config/app.json", ct);
                await AddFileAsync(
                    zip,
                    Path.Combine(AppConfig.DataRoot, "config", "game-names.json"),
                    "config/game-names.json",
                    ct);

                await AddDirectoryAsync(
                    zip,
                    Path.Combine(AppConfig.DataRoot, "data", "covers"),
                    "data/covers",
                    ct,
                    "*.png");

                foreach (var name in WorkFiles)
                {
                    await AddFileAsync(
                        zip,
                        Path.Combine(AppConfig.DataRoot, "data", "work", name),
                        "data/work/" + name,
                        ct);
                }

                // Data Protection 密钥不是展示数据，但保留它可以让新版本沿用旧密钥。
                await AddDirectoryAsync(
                    zip,
                    Path.Combine(AppConfig.DataRoot, "data", "keys"),
                    "data/keys",
                    ct);
            }

            File.Move(temp, targetPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(temp);
        }
    }

    public static async Task<UserDataImportResult> ImportAsync(
        string archivePath,
        CancellationToken ct)
    {
        if (!File.Exists(archivePath))
            return new(false, "导入失败：备份文件不存在。");

        var root = Path.GetFullPath(AppConfig.DataRoot);
        var stage = Path.Combine(root, ".import-" + Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(stage);
            var entries = 0;
            long totalBytes = 0;

            await using (var fs = new FileStream(
                archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                foreach (var entry in zip.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry.FullName.EndsWith("/", StringComparison.Ordinal))
                        continue;

                    var entryName = NormalizeEntryName(entry.FullName);
                    if (entryName is null || !IsAllowedEntry(entryName))
                        return new(false, $"导入失败：备份中包含不支持的文件：{entry.FullName}");

                    entries++;
                    if (entries > MaxEntries)
                        return new(false, "导入失败：备份文件条目过多。");

                    totalBytes += entry.Length;
                    if (totalBytes > MaxImportBytes)
                        return new(false, "导入失败：备份文件解压后过大。");

                    var destination = Path.Combine(
                        stage, entryName.Replace('/', Path.DirectorySeparatorChar));
                    if (!IsInside(stage, destination))
                        return new(false, "导入失败：备份文件包含越界路径。");

                    var destinationDir = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(destinationDir))
                        Directory.CreateDirectory(destinationDir);

                    await using var input = entry.Open();
                    await using var output = new FileStream(
                        destination, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, 81920, useAsync: true);
                    await input.CopyToAsync(output, 81920, ct);
                }
            }

            if (entries == 0)
                return new(false, "导入失败：备份文件为空。");

            var configPath = Path.Combine(stage, "config", "app.json");
            if (!File.Exists(configPath))
                return new(false, "导入失败：缺少 config/app.json，不是有效的“SM用户数据”。");

            AppSettings settings;
            try
            {
                var json = await File.ReadAllTextAsync(configPath, ct);
                settings = JsonSerializer.Deserialize<AppSettings>(json)
                           ?? throw new JsonException("配置为空");
            }
            catch (Exception ex)
            {
                return new(false, "导入失败：config/app.json 已损坏或格式不正确。" + ex.Message);
            }

            if (settings.Port is { } port && (port < 1 || port > 65535))
                return new(false, "导入失败：备份中的端口设置无效。");
            if (!string.IsNullOrWhiteSpace(settings.ListenAddress) &&
                settings.ListenAddress is not ("127.0.0.1" or "0.0.0.0"))
                return new(false, "导入失败：备份中的局域网监听地址无效。");

            var exclusionsPath = Path.Combine(stage, "data", "work", "exclusions.json");
            if (File.Exists(exclusionsPath))
            {
                try
                {
                    var json = await File.ReadAllTextAsync(exclusionsPath, ct);
                    if (!string.IsNullOrWhiteSpace(json) &&
                        JsonSerializer.Deserialize<List<ExclusionRecord>>(json) is null)
                        return new(false, "导入失败：排除记录文件为空或格式不正确。");
                }
                catch (Exception ex)
                {
                    return new(false, "导入失败：排除记录文件已损坏。" + ex.Message);
                }
            }

            var coversDir = Path.Combine(stage, "data", "covers");
            if (Directory.Exists(coversDir))
            {
                foreach (var cover in Directory.EnumerateFiles(
                             coversDir, "*.png", SearchOption.AllDirectories))
                {
                    if (!HasPngHeader(cover))
                        return new(false,
                            $"导入失败：自定义封面文件已损坏：{Path.GetFileName(cover)}");
                }
            }

            Directory.CreateDirectory(Path.Combine(stage, "data", "covers"));
            Directory.CreateDirectory(Path.Combine(stage, "data", "work"));

            return ApplyStaged(stage, root);
        }
        catch (InvalidDataException)
        {
            return new(false, "导入失败：文件不是有效的“SM用户数据”压缩包。");
        }
        catch (Exception ex)
        {
            return new(false, "导入失败：" + ex.Message);
        }
        finally
        {
            TryDeleteDirectory(stage);
        }
    }

    private static UserDataImportResult ApplyStaged(string stage, string root)
    {
        var backup = Path.Combine(root, ".import-backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(backup);

        var swaps = new List<(string Target, string Backup)>();
        try
        {
            ReplaceDirectory(
                Path.Combine(root, "config"),
                Path.Combine(stage, "config"),
                Path.Combine(backup, "config"),
                swaps);

            ReplaceDirectory(
                Path.Combine(root, "data", "covers"),
                Path.Combine(stage, "data", "covers"),
                Path.Combine(backup, "covers"),
                swaps);

            ReplaceDirectory(
                Path.Combine(root, "data", "work"),
                Path.Combine(stage, "data", "work"),
                Path.Combine(backup, "work"),
                swaps);

            var stagedKeys = Path.Combine(stage, "data", "keys");
            if (Directory.Exists(stagedKeys))
            {
                ReplaceDirectory(
                    Path.Combine(root, "data", "keys"),
                    stagedKeys,
                    Path.Combine(backup, "keys"),
                    swaps);
            }

            TryDeleteDirectory(backup);
            return new(true,
                "导入成功：已恢复设置、自定义封面、排除记录和运行数据。当前数据已被备份文件覆盖。");
        }
        catch (Exception ex)
        {
            // 任何一步失败都回滚已替换的目录，避免一半旧数据、一半新数据。
            var rollbackOk = true;
            for (var i = swaps.Count - 1; i >= 0; i--)
            {
                var (target, saved) = swaps[i];
                try
                {
                    if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
                    if (!string.IsNullOrEmpty(saved) && Directory.Exists(saved))
                        Directory.Move(saved, target);
                }
                catch
                {
                    rollbackOk = false;
                }
            }

            if (rollbackOk) TryDeleteDirectory(backup);
            return new(false, rollbackOk
                ? "导入失败：" + ex.Message + "（已恢复原数据）"
                : "导入失败：" + ex.Message + "（回滚未完全成功，原数据备份保留在：" + backup + "）");
        }
    }

    private static void ReplaceDirectory(
        string target,
        string staged,
        string backup,
        List<(string Target, string Backup)> swaps)
    {
        if (File.Exists(target))
            throw new IOException("目标路径不是文件夹：" + target);

        var parent = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        var hadTarget = Directory.Exists(target);
        if (hadTarget) Directory.Move(target, backup);

        // 无论原来是否存在，都记录下来；回滚时新目录也要删掉。
        swaps.Add((target, hadTarget ? backup : ""));

        if (Directory.Exists(staged))
            Directory.Move(staged, target);
        else
            Directory.CreateDirectory(target);
    }

    private static async Task AddDirectoryAsync(
        ZipArchive zip,
        string sourceDir,
        string entryPrefix,
        CancellationToken ct,
        string searchPattern = "*")
    {
        if (!Directory.Exists(sourceDir)) return;

        foreach (var file in Directory.EnumerateFiles(
                     sourceDir, searchPattern, SearchOption.AllDirectories)
                 .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
                    continue;
            }
            catch
            {
                continue;
            }

            var relative = Path.GetRelativePath(sourceDir, file).Replace('\\', '/');
            if (relative.StartsWith("../", StringComparison.Ordinal)) continue;
            await AddFileAsync(zip, file, entryPrefix + "/" + relative, ct);
        }
    }

    private static async Task AddFileAsync(
        ZipArchive zip,
        string sourcePath,
        string entryName,
        CancellationToken ct)
    {
        if (!File.Exists(sourcePath)) return;

        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        await using var input = new FileStream(
            sourcePath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
        await using var output = entry.Open();
        await input.CopyToAsync(output, 81920, ct);
    }

    private static string? NormalizeEntryName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (Path.IsPathRooted(raw) || raw.Contains(':')) return null;

        var name = raw.Replace('\\', '/');
        if (name.StartsWith("/", StringComparison.Ordinal)) return null;

        var parts = name.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        if (parts.Any(part => part is "." or "..")) return null;

        return string.Join('/', parts);
    }

    private static bool IsAllowedEntry(string name)
    {
        if (name == "config/app.json" || name == "config/game-names.json")
            return true;
        if (name is "data/work/exclusions.json" or "data/work/index.json"
            or "data/work/sources.json" or "data/work/devices.json")
            return true;
        if (name.StartsWith("data/covers/", StringComparison.Ordinal) &&
            name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            return true;
        if (name.StartsWith("data/keys/", StringComparison.Ordinal))
            return true;
        return false;
    }

    private static bool HasPngHeader(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[8];
            return stream.Read(header) == 8 &&
                   header[0] == 0x89 && header[1] == 0x50 &&
                   header[2] == 0x4E && header[3] == 0x47;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsInside(string root, string path)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) +
                Path.DirectorySeparatorChar;
        var p = Path.GetFullPath(path);
        return p.StartsWith(r, comparison);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}
