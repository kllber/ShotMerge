namespace ShotMerge.Core;

/// <summary>开发模式安全护栏：默认拒绝写入工程目录以外的路径，防止误碰真实 Steam 截图副本。</summary>
public sealed class SafetyGuard
{
    private readonly string _repoRoot;
    private readonly bool _allowExternal;

    public SafetyGuard(string repoRoot, bool allowExternal)
    {
        _repoRoot = Path.GetFullPath(repoRoot);
        _allowExternal = allowExternal;
    }

    public void EnsureWritable(string path)
    {
        var full = Path.GetFullPath(path);
        if (_allowExternal) return;
        if (!IsInside(_repoRoot, full))
            throw new InvalidOperationException(
                $"安全保护：当前为开发模式，拒绝写入工程外路径：{full}\n" +
                $"如确需写入真实目录，请显式设置 SHOTMERGE_ALLOW_EXTERNAL=1。");
    }

    public static bool IsInside(string root, string path)
    {
        var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var p = Path.GetFullPath(path);
        return p.StartsWith(r, StringComparison.OrdinalIgnoreCase)
               || string.Equals(p, r.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
    }
}
