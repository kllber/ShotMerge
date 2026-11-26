using Avalonia.Controls;
using Avalonia.Platform;

namespace ShotMerge.App;

/// <summary>主要机器版本统一窗口/任务栏图标。</summary>
internal static class AppIcons
{
    public static WindowIcon Window { get; } = new(
        AssetLoader.Open(new Uri("avares://ShotMerge.App/Assets/app-icon.png")));
}
