using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ShotMerge.Secondary;

public partial class ConfirmWindow : Window
{
    public ConfirmWindow() : this("")
    {
    }

    public ConfirmWindow(string message)
    {
        InitializeComponent();
        MessageText.Text = message;
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

    private void OnConfirm(object? sender, RoutedEventArgs e) => Close(true);
}
