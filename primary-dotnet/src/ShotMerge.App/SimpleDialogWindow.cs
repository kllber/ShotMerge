using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace ShotMerge.App;

/// <summary>简单的模态提示框，支持一个或两个按钮。</summary>
public sealed class SimpleDialogWindow : Window
{
    public SimpleDialogWindow(
        string title,
        string message,
        string primaryText,
        string? secondaryText = null)
    {
        Title = title;
        Icon = AppIcons.Window;
        Width = 480;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.Parse("#0E1014"));

        var root = new StackPanel
        {
            Margin = new Thickness(24),
            Spacing = 16,
        };

        root.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 18,
            FontWeight = FontWeight.Bold,
            Foreground = new SolidColorBrush(Color.Parse("#F2F5FA")),
        });

        root.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.Parse("#AEB7C6")),
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 10,
        };

        if (!string.IsNullOrWhiteSpace(secondaryText))
        {
            var secondary = new Button
            {
                Content = secondaryText,
                Classes = { "chip" },
            };
            secondary.Click += (_, _) => Close(false);
            buttons.Children.Add(secondary);
        }

        var primary = new Button
        {
            Content = primaryText,
            Classes = { "primary" },
        };
        primary.Click += (_, _) => Close(true);
        buttons.Children.Add(primary);

        root.Children.Add(buttons);
        Content = root;
    }
}
