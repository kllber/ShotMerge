namespace ShotMerge.Core;

/// <summary>
/// 路径工具：软件目录内的路径存相对路径，保证整个安装文件夹移动后仍可用。
/// </summary>
public static class PathUtil
{
    private static StringComparison Comparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>在 root 内则返回相对路径；在 root 外则原样返回绝对路径。</summary>
    public static string ToRelative(string root, string fullPath)
    {
        var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var p = Path.GetFullPath(fullPath);

        if (!string.Equals(p, r, Comparison) &&
            !p.StartsWith(r + Path.DirectorySeparatorChar, Comparison))
        {
            return p; // 外部路径保持绝对
        }

        return Path.GetRelativePath(r, p);
    }

    public static string Resolve(string root, string stored)
    {
        return Path.IsPathRooted(stored)
            ? Path.GetFullPath(stored)
            : Path.GetFullPath(Path.Combine(root, stored));
    }
}
