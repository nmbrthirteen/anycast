using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AnyCast;

sealed class MirrorView : ContentControl
{
    private readonly StackPanel cards = new();
    private readonly WrapPanel grid = new();

    public MirrorView()
    {
        var page = new StackPanel { Margin = new Thickness(24, 8, 24, 24) };
        page.Children.Add(cards);
        page.Children.Add(grid);
        Content = new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Loaded += (_, _) =>
        {
            App.Controller.PropertyChanged += Changed;
            App.Controller.LoadMirrorTargets();
            UpdateCards();
            UpdateGrid();
        };
        Unloaded += (_, _) => App.Controller.PropertyChanged -= Changed;
    }

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(CastController.TvScreenOn) or nameof(CastController.PlayingApps):
                UpdateCards();
                UpdateGrid();
                break;
            case nameof(CastController.MirrorTargets) or nameof(CastController.Thumbnails):
                UpdateGrid();
                break;
        }
    }

    private void UpdateCards()
    {
        var controller = App.Controller;
        cards.Children.Clear();

        cards.Children.Add(Card(
            controller.TvScreenOn ? "\uE7F4" : "\uE7F4",
            "TV screen",
            controller.TvScreenOn
                ? "On, to the right of your display. Anything you move there shows on the TV."
                : "A second screen that shows on your TV. Anything you move onto it plays there, while you keep using this screen.",
            controller.TvScreenOn ? UI.Action("Turn off", controller.Stop, false) : UI.Action("Turn on", controller.StartTVScreen, true)));

        var apps = controller.PlayingApps;
        FrameworkElement send;
        if (apps.Count > 1)
        {
            var button = UI.Action("Send to TV", () => { }, true);
            button.Click += (_, _) =>
            {
                var menu = new ContextMenu { PlacementTarget = button };
                foreach (var app in apps)
                {
                    var item = new MenuItem { Header = app.Name };
                    item.Click += (_, _) => controller.SendToTV(app);
                    menu.Items.Add(item);
                }
                menu.IsOpen = true;
            };
            send = button;
        }
        else
        {
            var button = UI.Action("Send to TV", () => controller.SendToTV(null), true);
            button.IsEnabled = apps.Count > 0;
            send = button;
        }
        cards.Children.Add(apps.FirstOrDefault() is { } first
            ? Card("\uE768",
                apps.Count > 1 ? string.Join(" and ", apps.Select(a => a.Name)) + " are playing" : $"{first.Name} is playing",
                "Moves its window onto the TV screen and keeps it playing there.", send, Icons.ForExe(first.Exe, first.Pid))
            : Card("\uE74F", "Nothing is playing", "Start a video and it shows up here.", send));

        cards.Children.Add(Card("\uE7FC", "Gaming or low delay",
            "Mirroring through AnyCast runs 1-2 seconds behind. Windows' Cast panel uses Miracast at about 100 ms, on TVs that support screen mirroring.",
            UI.Action("Open Cast panel", Shell.OpenCastPanel, false)));

        var pick = UI.Action("Choose window or screen", controller.StartMirrorWithPicker, false);
        pick.HorizontalAlignment = HorizontalAlignment.Left;
        pick.Margin = new Thickness(0, 14, 0, 4);
        cards.Children.Add(pick);
    }

    private void UpdateGrid()
    {
        var controller = App.Controller;
        var playing = controller.PlayingApps.Select(a => a.Pid).ToHashSet();
        grid.Children.Clear();
        foreach (var target in controller.MirrorTargets.Select((t, i) => (t, i)).OrderBy(x => (playing.Contains(x.t.Pid) ? 0 : 1, x.i)).Select(x => x.t))
            grid.Children.Add(MirrorCard(target, controller.Thumbnails.GetValueOrDefault(target), playing.Contains(target.Pid)));
    }

    private static Border Card(string glyph, string title, string detail, FrameworkElement action, ImageSource? image = null)
    {
        var row = new DockPanel();
        var icon = new Border
        {
            Width = 44, Height = 44, CornerRadius = new CornerRadius(12), Margin = new Thickness(0, 0, 14, 0),
            Background = UI.Res<Brush>("SubtleFillColorSecondaryBrush"),
            Child = image is not null
                ? new Image { Source = image, Width = 32, Height = 32 }
                : new TextBlock { Text = glyph, Style = UI.Res<Style>("Icon"), FontSize = 20, HorizontalAlignment = HorizontalAlignment.Center, Foreground = UI.Res<Brush>("AccentTextFillColorPrimaryBrush") },
        };
        DockPanel.SetDock(icon, Dock.Left);
        DockPanel.SetDock(action, Dock.Right);
        action.Margin = new Thickness(14, 0, 0, 0);
        row.Children.Add(icon);
        row.Children.Add(action);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, Style = UI.Res<Style>("Headline") });
        text.Children.Add(new TextBlock { Text = detail, Style = UI.Res<Style>("Secondary") });
        row.Children.Add(text);
        return UI.Card(row);
    }

    private static Button MirrorCard(MirrorTarget target, ImageSource? thumbnail, bool isPlaying)
    {
        var preview = new Grid { Height = 140 };
        preview.Children.Add(new Border { CornerRadius = new CornerRadius(10), Background = UI.Res<Brush>("SubtleFillColorSecondaryBrush") });
        preview.Children.Add(thumbnail is not null
            ? new Image { Source = thumbnail, Stretch = Stretch.Uniform }
            : new TextBlock { Text = target.IsScreen ? "\uE7F4" : "\uE737", Style = UI.Res<Style>("Icon"), FontSize = 32, HorizontalAlignment = HorizontalAlignment.Center });
        if (isPlaying)
        {
            preview.Children.Add(new Border
            {
                Style = UI.Res<Style>("Pill"), Background = Brushes.SeaGreen, Margin = new Thickness(8),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock { Text = "Playing", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White },
            });
        }
        var panel = new StackPanel();
        panel.Children.Add(preview);
        var label = new DockPanel { Margin = new Thickness(2, 10, 2, 0) };
        var glyph = new TextBlock { Text = target.IsScreen ? "\uE7F4" : "\uE737", Style = UI.Res<Style>("Icon"), Margin = new Thickness(0, 0, 8, 0) };
        DockPanel.SetDock(glyph, Dock.Left);
        label.Children.Add(glyph);
        label.Children.Add(new TextBlock { Text = target.Title, TextTrimming = TextTrimming.CharacterEllipsis });
        panel.Children.Add(label);
        var card = new Button
        {
            Content = panel, Width = 230, Margin = new Thickness(0, 0, 18, 18), Padding = new Thickness(10),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Top,
        };
        card.Click += (_, _) => App.Controller.StartMirror(target);
        return card;
    }
}
