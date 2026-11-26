using System.IO.Compression;
using System.Text;

namespace ShotMerge.OldDataExport;

internal static class Program
{
    private static readonly string[] WorkFiles =
    {
        "exclusions.json",
        "index.json",
        "sources.json",
        "devices.json",
    };

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.Title = "SM 用户数据导出工具";
        Console.WriteLine("========================================");
        Console.WriteLine("  ShotMerge 旧版用户数据导出工具");
        Console.WriteLine("  只读取旧版软件目录，不修改任何旧数据");
        Console.WriteLine("========================================");
        Console.WriteLine();

        try
        {
            var input = ReadInput(args);
            if (string.IsNullOrWhiteSpace(input))
            {
                Fail("没有输入软件安装目录。");
                return 1;
            }

            input = CleanPath(input);
            if (File.Exists(input) &&
                string.Equals(Path.GetFileName(input), "ShotMerge.App.exe",
                    StringComparison.OrdinalIgnoreCase))
            {
                input = Path.GetDirectoryName(input) ?? input;
            }

            var root = Path.GetFullPath(input);
            if (!Directory.Exists(root))
            {
                Fail("找不到旧版软件目录：" + root);
                return 1;
            }

            var configPath = Path.Combine(root, "config", "app.json");
            if (!File.Exists(configPath))
            {
                Fail("这个目录不像 ShotMerge 安装目录：缺少 config\\app.json。\n" +
                     "请选择旧版 ShotMerge.App.exe 所在的文件夹。");
                return 1;
            }

            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop))
                desktop = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop");

            if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop))
            {
                Fail("找不到桌面目录，请手动把文件保存到桌面后再试。");
                return 1;
            }

            var target = Path.Combine(desktop, "SM用户数据");
            if (File.Exists(target) && !args.Contains("--yes", StringComparer.OrdinalIgnoreCase))
            {
                Console.Write("桌面上已经有“SM用户数据”，覆盖吗？(Y/N)：");
                var answer = Console.ReadLine()?.Trim();
                if (!string.Equals(answer, "Y", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("已取消。");
                    Pause();
                    return 0;
                }
            }

            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var counts = Export(root, temp);
                File.Move(temp, target, overwrite: true);

                Console.WriteLine();
                Console.WriteLine("导出成功！");
                Console.WriteLine("文件位置：" + target);
                Console.WriteLine($"大小：{FormatSize(new FileInfo(target).Length)}");
                Console.WriteLine($"内容：{counts.Config} 个配置、{counts.Covers} 张封面、" +
                                  $"{counts.Work} 个运行数据、{counts.Keys} 个密钥文件");
                Console.WriteLine();
                Console.WriteLine("下一步：打开新版 ShotMerge → 设置 → 用户数据备份 → 导入用户数据。");
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }

            Pause();
            return 0;
        }
        catch (Exception ex)
        {
            Fail(ex.Message);
            return 1;
        }
    }

    private static string ReadInput(string[] args)
    {
        var positional = args
            .Where(x => !string.Equals(x, "--yes", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (positional.Length > 0)
            return string.Join(" ", positional);

        Console.WriteLine("请把旧版 ShotMerge 软件安装目录拖到这个窗口，");
        Console.WriteLine("或者直接粘贴目录路径，然后按回车：");
        Console.Write("> ");
        return Console.ReadLine() ?? "";
    }

    private static string CleanPath(string value)
    {
        value = value.Trim();
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') ||
             (value[0] == '\'' && value[^1] == '\'')))
            value = value[1..^1];
        return value.Trim();
    }

    private static (int Config, int Covers, int Work, int Keys) Export(
        string root, string targetPath)
    {
        var configCount = 0;
        var coverCount = 0;
        var workCount = 0;
        var keyCount = 0;

        using var fs = new FileStream(
            targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        if (AddFile(zip, root, "config/app.json", "config/app.json")) configCount++;
        if (AddFile(zip, root, "config/game-names.json", "config/game-names.json")) configCount++;

        coverCount += AddDirectory(zip, root, "data/covers", "*.png");
        foreach (var name in WorkFiles)
        {
            if (AddFile(zip, root, "data/work/" + name, "data/work/" + name))
                workCount++;
        }
        keyCount += AddDirectory(zip, root, "data/keys", "*");

        if (configCount + coverCount + workCount + keyCount == 0)
            throw new InvalidOperationException("旧版目录里没有可导出的用户数据。");

        return (configCount, coverCount, workCount, keyCount);
    }

    private static bool AddFile(
        ZipArchive zip, string root, string relativePath, string entryName)
    {
        var path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path)) return false;

        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var input = new FileStream(
            path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var output = entry.Open();
        input.CopyTo(output);
        return true;
    }

    private static int AddDirectory(
        ZipArchive zip, string root, string relativeDir, string pattern)
    {
        var dir = Path.Combine(root, relativeDir.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(dir)) return 0;

        var count = 0;
        foreach (var file in Directory.EnumerateFiles(
                     dir, pattern, SearchOption.AllDirectories)
                 .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
                    continue;
            }
            catch
            {
                continue;
            }

            var relative = Path.GetRelativePath(dir, file).Replace('\\', '/');
            if (relative.StartsWith("../", StringComparison.Ordinal)) continue;
            if (!AddFile(zip, dir, relative, relativeDir + "/" + relative))
                continue;
            count++;
        }

        return count;
    }

    private static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024
            ? $"{bytes / 1024.0 / 1024.0:0.0} MB"
            : $"{Math.Max(0, bytes / 1024.0):0.0} KB";

    private static void Fail(string message)
    {
        Console.WriteLine();
        Console.WriteLine("导出失败：" + message);
        Pause();
    }

    private static void Pause()
    {
        if (Console.IsInputRedirected) return;
        Console.WriteLine();
        Console.WriteLine("按任意键退出…");
        try { Console.ReadKey(intercept: true); } catch { }
    }
}
