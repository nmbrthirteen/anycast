using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AnyCast;

sealed class TabsView : ContentControl
{
    public TabsView(Browser browser)
    {
        if (browser.Tabs.Count == 0)
        {
            Content = Empty.Page("\uE737", "No tabs to show",
                $"Open a video in {browser.Name}. If it's open, Windows may not have shared its tabs yet. Refresh in a moment.",
                ("Refresh", () => App.Controller.RefreshTabs(), false));
            return;
        }
        var list = new StackPanel { Margin = new Thickness(24, 8, 24, 24) };
        var windows = browser.Tabs.GroupBy(t => t.Window).OrderBy(g => g.Key).ToList();
        foreach (var window in windows)
        {
            var header = windows.Count > 1 ? $"Window {window.Key}" : browser.Tabs.Count == 1 ? "1 tab" : $"{browser.Tabs.Count} tabs";
            list.Children.Add(new TextBlock { Text = header, Style = UI.Res<Style>("SectionHeader"), Margin = new Thickness(4, 12, 0, 6) });
            foreach (var tab in window) list.Children.Add(Row(tab));
        }
        Content = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private static FrameworkElement Row(BrowserTab tab)
    {
        var cast = new Button { Content = "Cast", Style = UI.Res<Style>("Primary"), Visibility = Visibility.Hidden, Margin = new Thickness(12, 0, 0, 0) };
        cast.Click += (_, _) => App.Controller.Cast(tab);
        DockPanel.SetDock(cast, Dock.Right);

        var row = new DockPanel { Background = Brushes.Transparent };
        row.Children.Add(cast);
        if (tab.IsActive)
        {
            var active = new Border { Style = UI.Res<Style>("Pill"), Child = new TextBlock { Text = "Active", FontSize = 11, FontWeight = FontWeights.SemiBold } };
            DockPanel.SetDock(active, Dock.Right);
            row.Children.Add(active);
        }
        // A generic icon, since loading each site's favicon would contact every host you have open.
        var icon = new Border
        {
            Width = 32, Height = 32, CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 12, 0),
            Background = UI.Res<Brush>("SubtleFillColorSecondaryBrush"),
            Child = new TextBlock { Text = "\uE774", Style = UI.Res<Style>("Icon"), HorizontalAlignment = HorizontalAlignment.Center },
        };
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = tab.Title, TextTrimming = TextTrimming.CharacterEllipsis });
        if (tab.Host.Length > 0) text.Children.Add(new TextBlock { Text = tab.Host, FontSize = 12, Style = UI.Res<Style>("Secondary") });
        row.Children.Add(text);

        var item = new Border { Child = row, Padding = new Thickness(8, 6, 8, 6), CornerRadius = new CornerRadius(8), Background = Brushes.Transparent };
        item.MouseEnter += (_, _) =>
        {
            cast.Visibility = Visibility.Visible;
            item.Background = UI.Res<Brush>("SubtleFillColorSecondaryBrush");
        };
        item.MouseLeave += (_, _) =>
        {
            cast.Visibility = Visibility.Hidden;
            item.Background = Brushes.Transparent;
        };
        item.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2) App.Controller.Cast(tab);
        };
        return item;
    }
}

static class Empty
{
    public static FrameworkElement Page(string glyph, string title, string description, params (string Title, Action Action, bool Primary)[] actions)
    {
        var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 460 };
        panel.Children.Add(new TextBlock { Text = glyph, Style = UI.Res<Style>("Icon"), FontSize = 36, HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = UI.Res<Brush>("TextFillColorSecondaryBrush") });
        panel.Children.Add(new TextBlock { Text = title, Style = UI.Res<Style>("Title"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 6) });
        panel.Children.Add(new TextBlock { Text = description, Style = UI.Res<Style>("Secondary"), TextAlignment = TextAlignment.Center });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0) };
        foreach (var (text, action, primary) in actions)
        {
            var button = new Button { Content = text, Margin = new Thickness(4, 0, 4, 0), Padding = new Thickness(14, 6, 14, 6) };
            if (primary) button.Style = UI.Res<Style>("Primary");
            button.Click += (_, _) => action();
            buttons.Children.Add(button);
        }
        panel.Children.Add(buttons);
        return panel;
    }
}
