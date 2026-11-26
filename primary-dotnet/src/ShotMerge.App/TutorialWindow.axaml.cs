using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using ShotMerge.Server;

namespace ShotMerge.App;

public partial class TutorialWindow : Window
{
    private readonly string[] _tocNames =
    {
        "TocWelcome", "TocVersions", "TocBasics", "TocNewUser", "TocCase1", "TocCase2",
        "TocFull", "TocInterop", "TocLan", "TocSecondaryInstall", "TocSecondaryUsage",
        "TocSecondaryWindowsInstall", "TocSecondaryWindowsUsage", "TocHistory", "TocFaq",
    };

    private readonly string[] _pageNames =
    {
        "SecWelcome", "SecVersions", "SecBasics", "SecNewUser", "SecCase1", "SecCase2",
        "SecFull", "SecInterop", "SecLan", "SecSecondaryInstall", "SecSecondaryUsage",
        "SecSecondaryWindowsInstall", "SecSecondaryWindowsUsage", "SecHistory", "SecFaq",
    };

    public TutorialWindow()
    {
        AvaloniaXamlLoader.Load(this);
        Icon = AppIcons.Window;
    }

    private void OnTocClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string target) return;

        ShowPage(target);
        SetActiveToc(target);
    }

    private void ShowPage(string target)
    {
        foreach (var name in _pageNames)
        {
            if (this.FindControl<Control>(name) is not { } page) continue;
            page.IsVisible = string.Equals(name, target, StringComparison.Ordinal);
        }

        if (this.FindControl<ScrollViewer>("ContentScroll") is { } scroll)
            scroll.Offset = new Vector(0, 0);
    }

    private void SetActiveToc(string target)
    {
        foreach (var name in _tocNames)
        {
            if (this.FindControl<Button>(name) is not { } toc) continue;
            var active = string.Equals(toc.Tag as string, target, StringComparison.Ordinal);
            if (active)
            {
                if (!toc.Classes.Contains("active")) toc.Classes.Add("active");
            }
            else
            {
                toc.Classes.Remove("active");
            }
        }
    }

    private void OnStart(object? sender, RoutedEventArgs e)
    {
        if (this.FindControl<CheckBox>("DontShowAgainCheck")?.IsChecked == true)
        {
            var settings = AppConfig.Settings;
            settings.TutorialShown = true;
            SettingsStore.Save(settings);
            AppConfig.ReloadSettings();
        }

        Close();
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        Close();
        e.Handled = true;
    }
}
