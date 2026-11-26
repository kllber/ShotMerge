using System;
using System.ComponentModel;
using Avalonia.Media.Imaging;

namespace ShotMerge.App;

public sealed class GalleryItem : INotifyPropertyChanged
{
    private Bitmap? _cover;

    public long AppId { get; init; }
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public string Source { get; init; } = "";
    public int Count { get; init; }
    public DateTime Latest { get; init; }
    public string FolderPath { get; init; } = "";
    public string? CoverPath { get; init; }
    public string? CustomCoverPath { get; init; }
    public IReadOnlyList<string> Files { get; init; } = Array.Empty<string>();

    public Bitmap? Cover
    {
        get => _cover;
        set
        {
            if (ReferenceEquals(_cover, value)) return;
            _cover = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Cover)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
