using Avalonia.Media;

namespace ShotMerge.App;

public sealed class ConnectionDevice
{
    public string Name { get; init; } = "";
    public string Detail { get; init; } = "";
    public string Status { get; init; } = "";
    public IBrush StatusBrush { get; init; } =
        new SolidColorBrush(Color.Parse("#6F7A8C"));
}
