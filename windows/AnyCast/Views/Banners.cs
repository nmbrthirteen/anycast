using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AnyCast;

static class Banner
{
    public static Border Frame(UIElement content) => new()
    {
        Child = content,
        CornerRadius = new CornerRadius(18),
        Padding = new Thickness(14, 9, 14, 9),
        Margin = new Thickness(0, 4, 0, 0),
        BorderThickness = new Thickness(1),
        Background = UI.Res<Brush>("SolidBackgroundFillColorTertiaryBrush"),
        BorderBrush = UI.Res<Brush>("CardStrokeColorDefaultBrush"),
        HorizontalAlignment = HorizontalAlignment.Center,
    };

    public static TextBlock Glyph(string glyph, Brush? color = null) => new()
    {
        Text = glyph,
        FontFamily = UI.Res<FontFamily>("Icons"),
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 10, 0),
        Foreground = color ?? UI.Res<Brush>("TextFillColorPrimaryBrush"),
    };

    public static Brush Warning => Brushes.Orange;
}

sealed class ToolsBanner : ContentControl
{
    public ToolsBanner()
    {
        ToolStatus.Shared.PropertyChanged += Changed;
        Unloaded += (_, _) => ToolStatus.Shared.PropertyChanged -= Changed;
        Update();
    }

    private void Changed(object? sender, PropertyChangedEventArgs e) => App.OnMain(Update);

    private void Update()
    {
        switch (ToolStatus.Shared.State)
        {
            case ToolState.Downloading d:
                var panel = new StackPanel { Width = 360 };
                panel.Children.Add(new TextBlock { Text = "Setting up video tools, one time only", FontWeight = FontWeights.SemiBold });
                panel.Children.Add(new ProgressBar
                {
                    Margin = new Thickness(0, 6, 0, 6),
                    IsIndeterminate = d.Total == 0,
                    Maximum = Math.Max(d.Total, 1),
                    Value = d.Done,
                    Height = 4,
                });
                panel.Children.Add(new TextBlock
                {
                    Text = d.Total > 0 ? $"{d.Step}: {d.Done / 1_000_000} MB of {d.Total / 1_000_000} MB" : d.Step,
                    FontSize = 12,
                    Style = UI.Res<Style>("Secondary"),
                });
                Content = Banner.Frame(panel);
                break;
            case ToolState.Failed f:
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(Banner.Glyph("\uE7BA", Banner.Warning));
                row.Children.Add(new TextBlock { Text = f.Reason, TextWrapping = TextWrapping.Wrap, MaxWidth = 380, VerticalAlignment = VerticalAlignment.Center });
                var retry = new Button { Content = "Try again", Margin = new Thickness(10, 0, 0, 0) };
                retry.Click += (_, _) => ToolStatus.Shared.Retry();
                row.Children.Add(retry);
                Content = Banner.Frame(row);
                break;
            default:
                Content = null;
                break;
        }
    }
}

sealed class StatusBanner : ContentControl
{
    private CastController? controller;

    public StatusBanner()
    {
        DataContextChanged += (_, _) =>
        {
            if (controller is not null) controller.PropertyChanged -= Changed;
            controller = DataContext as CastController;
            if (controller is not null) controller.PropertyChanged += Changed;
            Update();
        };
    }

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CastController.Working) or nameof(CastController.Message)) Update();
    }

    private void Update()
    {
        if (controller?.Working is { } working)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new ProgressBar { IsIndeterminate = true, Width = 16, Height = 16, Margin = new Thickness(0, 0, 10, 0) });
            row.Children.Add(new TextBlock { Text = working, VerticalAlignment = VerticalAlignment.Center });
            Content = Banner.Frame(row);
        }
        else if (controller?.Message is { } message)
        {
            var row = new DockPanel();
            row.Children.Add(Banner.Glyph("\uE7BA", Banner.Warning));
            var close = new Button { Content = Banner.Glyph("\uE8BB"), Padding = new Thickness(4), Margin = new Thickness(10, 0, 0, 0), Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
            ((TextBlock)close.Content).Margin = new Thickness(0);
            close.Click += (_, _) => controller.Message = null;
            DockPanel.SetDock(close, Dock.Right);
            row.Children.Add(close);
            row.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 460, VerticalAlignment = VerticalAlignment.Center });
            Content = Banner.Frame(row);
        }
        else
        {
            Content = null;
        }
    }
}
