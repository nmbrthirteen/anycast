using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace AnyCast;

sealed class FilesView : ContentControl
{
    private readonly StackPanel recent = new();

    public FilesView()
    {
        var chooser = new Button
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(24),
            MinHeight = 170,
            Content = UI.Stack(
                new TextBlock { Text = "\uE896", Style = UI.Res<Style>("Icon"), FontSize = 32, HorizontalAlignment = HorizontalAlignment.Center, Foreground = UI.Res<Brush>("AccentTextFillColorPrimaryBrush") },
                new TextBlock { Text = "Drop a video, song, or photo anywhere in this window", Style = UI.Res<Style>("Headline"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 4) },
                new TextBlock { Text = "Or click to choose a file. Files your TV can play are sent untouched.", Style = UI.Res<Style>("Secondary"), HorizontalAlignment = HorizontalAlignment.Center }),
        };
        chooser.Click += (_, _) => Choose();
        var page = new DockPanel { Margin = new Thickness(24, 8, 24, 24) };
        DockPanel.SetDock(chooser, Dock.Top);
        page.Children.Add(chooser);
        page.Children.Add(new ScrollViewer { Content = recent, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 12, 0, 0) });
        Content = page;
        Loaded += (_, _) =>
        {
            App.Controller.PropertyChanged += Changed;
            Update();
        };
        Unloaded += (_, _) => App.Controller.PropertyChanged -= Changed;
    }

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CastController.RecentFiles)) Update();
    }

    private void Update()
    {
        recent.Children.Clear();
        if (App.Controller.RecentFiles.Count == 0) return;
        recent.Children.Add(new TextBlock { Text = "Recent", Style = UI.Res<Style>("SectionHeader"), Margin = new Thickness(4, 8, 0, 6) });
        foreach (var path in App.Controller.RecentFiles)
        {
            var row = new DockPanel();
            var icon = new Image { Source = Icons.ForFile(path), Width = 28, Height = 28, Margin = new Thickness(0, 0, 12, 0) };
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            row.Children.Add(UI.Stack(
                new TextBlock { Text = Path.GetFileName(path), TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = Path.GetDirectoryName(path) ?? "", FontSize = 12, Style = UI.Res<Style>("Secondary"), TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis }));
            var button = new Button
            {
                Content = row,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 0, 0, 2),
            };
            button.Click += (_, _) => App.Controller.CastFile(path);
            recent.Children.Add(button);
        }
    }

    private static void Choose()
    {
        var patterns = string.Join(';', Planner.FileExtensions.Select(e => $"*.{e}"));
        var dialog = new OpenFileDialog { Filter = $"Videos, music, and photos|{patterns}|All files|*.*" };
        if (dialog.ShowDialog() == true) App.Controller.CastFile(dialog.FileName);
    }
}
