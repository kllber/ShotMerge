using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ShotMerge.ImportTool;

/// <summary>
/// Steam 原生截图转换工具（独立控制台程序）。
///
/// 输入：...\Steam\userdata\&lt;账户ID&gt;\760\remote
/// 输出：桌面\图片转化\&lt;AppID&gt;_&lt;时间戳&gt;_&lt;序号&gt;.&lt;扩展名&gt;
///
/// 规则：
/// - 只读源目录，只复制，不移动、不改原文件；
/// - AppID 只从 screenshots 的父文件夹名取，绝不从文件名猜；
/// - 只处理 screenshots 第一层的“时间戳_序号.扩展名”；
/// - 不递归 thumbnails，不处理其他文件；
/// - 同名不覆盖，冲突自动加 __2、__3；
/// - 复制时流式计算 SHA-256，写临时文件后原子改名；
/// - 生成“转换报告.csv”和“未处理清单.txt”。
/// </summary>
internal static class Program
{
    private const int BufferSize = 1024 * 1024;

    private static readonly Regex NativeName = new(
        @"^(?<ts>\d{10,16})_(?<seq>\d+)(?<ext>\.[A-Za-z0-9]+)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".avif",
    };

    private sealed record Candidate(
        string Source,
        long AppId,
        string Timestamp,
        string Sequence,
        string Extension,
        string TargetName,
        long Size);

    private sealed class ReportRow
    {
        public string Source { get; init; } = "";
        public long AppId { get; init; }
        public string OriginalName { get; init; } = "";
        public string TargetName { get; init; } = "";
        public long Size { get; init; }
        public string Sha256 { get; init; } = "";
        public string Status { get; init; } = "";
        public string Note { get; init; } = "";
    }

    private sealed record ScanResult(
        List<Candidate> Candidates,
        List<ReportRow> Skipped,
        int NumericAppFolders,
        int ScreenshotFolders,
        int AppsWithoutScreenshots);

    public static int Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch
        {
            // 某些重定向环境没有控制台编码，忽略。
        }

        string? input = null;
        string? output = null;
        var dryRun = false;
        var yes = false;
        var merge = false;
        var pause = true;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--help":
                case "-h":
                    PrintHelp();
                    return 0;
                case "--output":
                    if (i + 1 < args.Length) output = args[++i];
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--yes":
                case "-y":
                    yes = true;
                    break;
                case "--merge":
                    merge = true;
                    break;
                case "--no-pause":
                    pause = false;
                    break;
                default:
                    if (!args[i].StartsWith("-", StringComparison.Ordinal) && input is null)
                        input = args[i];
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(input))
        {
            Console.WriteLine("Steam 原生截图转换工具");
            Console.WriteLine("请把 ...\\Steam\\userdata\\<账户ID>\\760\\remote 文件夹拖到窗口，或输入路径：");
            input = Console.ReadLine();
        }

        input = input?.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(input))
        {
            Console.Error.WriteLine("没有输入路径。");
            return 2;
        }

        string remote;
        try
        {
            remote = Path.GetFullPath(input);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("路径无效：" + ex.Message);
            return 2;
        }

        if (!Directory.Exists(remote))
        {
            Console.Error.WriteLine("目录不存在：" + remote);
            return 2;
        }

        Console.WriteLine("输入：" + remote);
        var scan = Scan(remote);
        PrintScanSummary(scan);

        if (scan.Candidates.Count == 0)
        {
            Console.WriteLine("没有找到可转换的截图，未创建输出目录。");
            PauseBeforeExit(pause);
            return 2;
        }

        var outputDir = ResolveOutputDirectory(output, merge);
        if (IsInside(remote, outputDir))
        {
            Console.Error.WriteLine("输出目录不能放在输入目录里面：" + outputDir);
            return 2;
        }

        Console.WriteLine("输出：" + outputDir);

        if (dryRun)
        {
            Console.WriteLine();
            Console.WriteLine("预览映射（最多 30 条）：");
            foreach (var c in scan.Candidates.Take(30))
                Console.WriteLine($"  {Path.GetFileName(c.Source)}  ->  {c.TargetName}");
            if (scan.Candidates.Count > 30)
                Console.WriteLine($"  ... 其余 {scan.Candidates.Count - 30} 条");

            Console.WriteLine();
            Console.WriteLine("这是预览模式，没有写入任何文件。去掉 --dry-run 后执行。");
            PauseBeforeExit(pause);
            return 0;
        }

        if (!yes)
        {
            Console.Write($"准备复制 {scan.Candidates.Count} 张截图到“{outputDir}”，继续？[y/N] ");
            var answer = Console.ReadLine()?.Trim();
            if (!string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("已取消。");
                return 0;
            }
        }

        try
        {
            Directory.CreateDirectory(outputDir);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("无法创建输出目录：" + outputDir + "，" + ex.Message);
            return 2;
        }

        var rows = new List<ReportRow>(scan.Candidates.Count + scan.Skipped.Count);
        rows.AddRange(scan.Skipped);

        var converted = 0;
        var existing = 0;
        var conflicts = 0;
        var failed = 0;

        foreach (var candidate in scan.Candidates)
        {
            var targetName = candidate.TargetName;
            var target = Path.Combine(outputDir, targetName);
            var note = "";

            try
            {
                if (File.Exists(target))
                {
                    if (SameContent(candidate.Source, target))
                    {
                        existing++;
                        rows.Add(ToRow(candidate, targetName, "", "已存在，跳过",
                            "目标同名且内容相同"));
                        continue;
                    }

                    target = NextAvailableName(outputDir, targetName);
                    targetName = Path.GetFileName(target);
                    conflicts++;
                    note = "目标同名不同内容，已加序号，未覆盖";
                }

                var temp = Path.Combine(outputDir, "." + Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    var hash = CopyWithHash(candidate.Source, temp);

                    var writtenSize = new FileInfo(temp).Length;
                    if (writtenSize != candidate.Size)
                        throw new IOException($"复制后大小不一致：{writtenSize} != {candidate.Size}");

                    if (writtenSize > 0)
                    {
                        try
                        {
                            File.SetLastWriteTimeUtc(temp, File.GetLastWriteTimeUtc(candidate.Source));
                        }
                        catch { }
                    }

                    File.Move(temp, target);
                    converted++;
                    rows.Add(ToRow(candidate, targetName, hash, "已转换", note));
                }
                catch
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                    throw;
                }
            }
            catch (Exception ex)
            {
                failed++;
                rows.Add(ToRow(candidate, targetName, "", "失败", ex.Message));
                Console.Error.WriteLine($"失败：{candidate.Source} -> {ex.Message}");
            }

            var processed = converted + existing + failed;
            if (processed % 25 == 0)
                Console.WriteLine($"进度：{processed}/{scan.Candidates.Count}");
        }

        WriteReport(outputDir, rows);
        WriteSkipped(outputDir, rows);

        Console.WriteLine();
        Console.WriteLine(
            $"转换完成，成功 {converted} 张，失败 {failed} 张，" +
            $"跳过/未改 {scan.Skipped.Count + existing} 张。");
        Console.WriteLine("输出目录：" + outputDir);
        var reportFolder = string.IsNullOrWhiteSpace(output)
            ? $"桌面“{Path.GetFileName(outputDir)}”文件夹"
            : $"“{outputDir}”文件夹";
        Console.WriteLine(
            $"详细报告见{reportFolder}内的“未处理清单.txt”和“转换报告.csv”。");
        PauseBeforeExit(pause);

        return failed > 0 ? 1 : 0;
    }

    private static ScanResult Scan(string remote)
    {
        var candidates = new List<Candidate>();
        var skipped = new List<ReportRow>();
        var numericApps = 0;
        var screenshotFolders = 0;
        var withoutScreenshots = 0;

        foreach (var appDir in Directory.EnumerateDirectories(remote)
                     .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var appName = Path.GetFileName(appDir);
            if (!long.TryParse(appName, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) ||
                appId <= 0)
            {
                continue;
            }

            numericApps++;
            var screenshots = Path.Combine(appDir, "screenshots");
            if (!Directory.Exists(screenshots))
            {
                withoutScreenshots++;
                continue;
            }

            screenshotFolders++;

            foreach (var file in Directory.EnumerateFiles(screenshots, "*", SearchOption.TopDirectoryOnly)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                var originalName = Path.GetFileName(file);
                var match = NativeName.Match(originalName);

                if (!match.Success)
                {
                    skipped.Add(new ReportRow
                    {
                        Source = file,
                        AppId = appId,
                        OriginalName = originalName,
                        Status = "跳过",
                        Note = "文件名不是 时间戳_序号.扩展名",
                    });
                    continue;
                }

                var extension = match.Groups["ext"].Value;
                if (!ImageExtensions.Contains(extension))
                {
                    skipped.Add(new ReportRow
                    {
                        Source = file,
                        AppId = appId,
                        OriginalName = originalName,
                        Status = "跳过",
                        Note = "扩展名不在支持列表",
                    });
                    continue;
                }

                long size;
                try { size = new FileInfo(file).Length; }
                catch (Exception ex)
                {
                    skipped.Add(new ReportRow
                    {
                        Source = file,
                        AppId = appId,
                        OriginalName = originalName,
                        Status = "跳过",
                        Note = "读取文件大小失败：" + ex.Message,
                    });
                    continue;
                }

                var timestamp = match.Groups["ts"].Value;
                var sequence = match.Groups["seq"].Value;
                candidates.Add(new Candidate(
                    file,
                    appId,
                    timestamp,
                    sequence,
                    extension,
                    $"{appId}_{timestamp}_{sequence}{extension}",
                    size));
            }
        }

        return new ScanResult(candidates, skipped, numericApps, screenshotFolders, withoutScreenshots);
    }

    private static void PrintScanSummary(ScanResult scan)
    {
        Console.WriteLine($"AppID 文件夹：{scan.NumericAppFolders} 个");
        Console.WriteLine($"含 screenshots：{scan.ScreenshotFolders} 个（无 screenshots 的 AppID {scan.AppsWithoutScreenshots} 个）");
        Console.WriteLine($"可转换截图：{scan.Candidates.Count} 张");
        Console.WriteLine($"跳过文件：{scan.Skipped.Count} 个");

        foreach (var c in scan.Candidates.Take(5))
            Console.WriteLine($"  示例：{Path.GetFileName(c.Source)} -> {c.TargetName}");
    }

    private static string ResolveOutputDirectory(string? requested, bool merge)
    {
        if (!string.IsNullOrWhiteSpace(requested))
            return Path.GetFullPath(requested.Trim().Trim('"'));

        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrWhiteSpace(desktop))
        {
            desktop = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Desktop");
        }
        if (string.IsNullOrWhiteSpace(desktop))
            desktop = Directory.GetCurrentDirectory();

        var baseDir = Path.Combine(desktop, "图片转化");
        if (!merge && Directory.Exists(baseDir) &&
            Directory.EnumerateFileSystemEntries(baseDir).Any())
        {
            baseDir = Path.Combine(
                desktop,
                "图片转化_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture));
        }

        return Path.GetFullPath(baseDir);
    }

    private static string NextAvailableName(string outputDir, string targetName)
    {
        var stem = Path.GetFileNameWithoutExtension(targetName);
        var extension = Path.GetExtension(targetName);

        for (var i = 2; i < 100000; i++)
        {
            var candidate = Path.Combine(outputDir, $"{stem}__{i}{extension}");
            if (!File.Exists(candidate)) return candidate;
        }

        throw new IOException("无法找到可用的不冲突文件名：" + targetName);
    }

    private static bool SameContent(string source, string target)
    {
        try
        {
            if (new FileInfo(source).Length != new FileInfo(target).Length) return false;
            return string.Equals(HashFile(source), HashFile(target), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string HashFile(string path)
    {
        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, BufferSize, FileOptions.SequentialScan);
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>复制并返回源文件 SHA-256；只读一遍源文件。</summary>
    private static string CopyWithHash(string source, string targetTemp)
    {
        using var input = new FileStream(
            source, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, BufferSize, FileOptions.SequentialScan);
        using var output = new FileStream(
            targetTemp, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, BufferSize, FileOptions.SequentialScan);
        using var sha = SHA256.Create();

        var buffer = new byte[BufferSize];
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            sha.TransformBlock(buffer, 0, read, null, 0);
            output.Write(buffer, 0, read);
        }

        sha.TransformFinalBlock(buffer, 0, 0);
        output.Flush(flushToDisk: true);

        return Convert.ToHexString(sha.Hash ?? Array.Empty<byte>()).ToLowerInvariant();
    }

    private static ReportRow ToRow(Candidate c, string targetName, string hash, string status, string note)
    {
        return new ReportRow
        {
            Source = c.Source,
            AppId = c.AppId,
            OriginalName = Path.GetFileName(c.Source),
            TargetName = targetName,
            Size = c.Size,
            Sha256 = hash,
            Status = status,
            Note = note,
        };
    }

    private static void WriteReport(string outputDir, List<ReportRow> rows)
    {
        var path = Path.Combine(outputDir, "转换报告.csv");
        using var writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        writer.WriteLine("源路径,AppID,原文件名,目标文件名,大小,SHA256,状态,说明");
        foreach (var row in rows)
        {
            writer.WriteLine(string.Join(",",
                Csv(row.Source),
                row.AppId.ToString(CultureInfo.InvariantCulture),
                Csv(row.OriginalName),
                Csv(row.TargetName),
                row.Size.ToString(CultureInfo.InvariantCulture),
                Csv(row.Sha256),
                Csv(row.Status),
                Csv(row.Note)));
        }
    }

    private static void WriteSkipped(string outputDir, List<ReportRow> rows)
    {
        var path = Path.Combine(outputDir, "未处理清单.txt");
        using var writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        foreach (var row in rows.Where(r => r.Status is "跳过" or "失败"))
        {
            writer.WriteLine($"[{row.Status}] {row.Source}");
            if (!string.IsNullOrWhiteSpace(row.Note))
                writer.WriteLine("  原因：" + row.Note);
        }
    }

    private static string Csv(string value)
    {
        if (value.Contains('"') || value.Contains(',') || value.Contains('\n') || value.Contains('\r'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        return value;
    }

    private static bool IsInside(string parent, string child)
    {
        var p = Path.GetFullPath(parent)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                Path.DirectorySeparatorChar;
        var c = Path.GetFullPath(child);
        return c.StartsWith(p, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(
                   c.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                   p.TrimEnd(Path.DirectorySeparatorChar),
                   StringComparison.OrdinalIgnoreCase);
    }

    private static void PauseBeforeExit(bool pause)
    {
        if (!pause) return;

        try
        {
            Console.WriteLine();
            Console.WriteLine("按任意键退出本软件。");
            Console.ReadKey(intercept: true);
        }
        catch
        {
            // 没有交互式控制台时直接退出。
        }
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
Steam 原生截图转换工具

用法：
  ShotMerge.ImportTool.exe "C:\...\userdata\<账户ID>\760\remote"
  ShotMerge.ImportTool.exe "C:\...\760\remote" --output "D:\图片转化" --yes

参数：
  --output <目录>   指定输出目录（默认为桌面\图片转化）
  --dry-run         只预览，不复制
  --yes             不询问，直接执行
  --merge           输出目录已存在时直接合并（仍不覆盖同名不同内容）
  --no-pause        结束时不等待按键（自动化用）
  --help            显示帮助

规则：
  - 只处理 remote\<AppID>\screenshots 第一层
  - 原生文件名必须是 时间戳_序号.扩展名
  - 输出文件名 = AppID_时间戳_序号.扩展名
  - 只复制，不修改源文件；同名不同内容自动加 __2、__3
""");
    }
}
