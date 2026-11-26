using System;
using System.ComponentModel;
using Avalonia.Media.Imaging;

namespace ShotMerge.App;

public sealed class ScreenshotItem : INotifyPropertyChanged
{
    private Bitmap? _thumb;
    private bool _isSelected;

    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
    public string TimeText { get; init; } = "";
    public string Source { get; init; } = "";
    public long AppId { get; init; }
    public DateTime Time { get; init; }

    public Bitmap? Thumb
    {
        get => _thumb;
        set
        {
            if (ReferenceEquals(_thumb, value)) return;
            _thumb = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumb)));
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
