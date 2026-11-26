using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ShotMerge.Secondary;

public partial class FirstRunWindow : Window
{
    public FirstRunWindow()
    {
        InitializeComponent();
    }

    private void OnAccept(object? sender, RoutedEventArgs e) => Close(true);

    private void OnExit(object? sender, RoutedEventArgs e) => Close(false);
}
