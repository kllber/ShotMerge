using Avalonia.Media;

namespace ShotMerge.App;

public sealed class TransferItem
{
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public string Device { get; init; } = "";
    public string StatusText { get; init; } = "";
    public double Progress { get; init; }
    public string TimeText { get; init; } = "";
    public IBrush StatusBrush { get; init; } =
        new SolidColorBrush(Color.Parse("#6F7A8C"));
}
