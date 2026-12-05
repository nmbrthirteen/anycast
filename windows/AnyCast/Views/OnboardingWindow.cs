using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace AnyCast;

sealed class OnboardingWindow : Window
{
    private const int Steps = 4;
    private int step;
    private readonly ContentControl body = new();
    private readonly StackPanel dots = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button back;
    private readonly Button next;
    private CastController Controller => (CastController)DataContext;

    public OnboardingWindow()
    {
        Title = "Welcome to AnyCast";
        Width = 520;
        Height = 480;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        back = UI.Action("Back", () => Go(step - 1));
        next = UI.Action("", Advance, primary: true);
        next.IsDefault = true;
        back.Margin = new Thickness(0, 0, 8, 0);

        var footer = new DockPanel { Margin = new Thickness(24) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(back);
        buttons.Children.Add(next);
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        footer.Children.Add(dots);
        var layout = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        body.Margin = new Thickness(40, 20, 40, 0);
        layout.Children.Add(body);
        Content = layout;

        Loaded += (_, _) =>
        {
            Controller.PropertyChanged += Changed;
            Go(0);
        };
        Closed += (_, _) =>
        {
            Controller.PropertyChanged -= Changed;
            Prefs.Shared.Onboarded = true;
        };
    }

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (step == 1 && e.PropertyName is nameof(CastController.Renderers) or nameof(CastController.Scanning)) Go(1);
        if (step == 2 && e.PropertyName == nameof(CastController.Browsers)) Go(2);
    }

    private void Advance()
    {
        if (step == Steps - 1) Close();
        else Go(step + 1);
    }

    private async void Go(int index)
    {
        step = index;
        back.Visibility = step > 0 && step < Steps - 1 ? Visibility.Visible : Visibility.Collapsed;
        next.Content = step switch { 0 => "Get started", Steps - 1 => "Start casting", _ => "Continue" };
        dots.Children.Clear();
        for (var i = 0; i < Steps; i++)
        {
            dots.Children.Add(new Rectangle
            {
                Width = i == step ? 18 : 6, Height = 6, RadiusX = 3, RadiusY = 3, Margin = new Thickness(0, 0, 6, 0),
                Fill = i == step ? UI.Res<Brush>("AccentFillColorDefaultBrush") : UI.Res<Brush>("ControlStrongFillColorDisabledBrush"),
            });
        }
        body.Content = step switch
        {
            0 => Welcome(),
            1 => FindTV(),
            2 => await Permissions(),
            _ => Done(),
        };
    }

    private static StackPanel Header(string glyph, string title, string subtitle)
    {
        var circle = new Border
        {
            Width = 76, Height = 76, CornerRadius = new CornerRadius(38), HorizontalAlignment = HorizontalAlignment.Center,
            Background = UI.Res<Brush>("SubtleFillColorSecondaryBrush"),
            Child = new TextBlock { Text = glyph, Style = UI.Res<Style>("Icon"), FontSize = 32, HorizontalAlignment = HorizontalAlignment.Center, Foreground = UI.Res<Brush>("AccentTextFillColorPrimaryBrush") },
        };
        var heading = UI.Text(title, "Title");
        heading.HorizontalAlignment = HorizontalAlignment.Center;
        heading.Margin = new Thickness(0, 12, 0, 6);
        var detail = UI.Text(subtitle, "Secondary");
        detail.TextAlignment = TextAlignment.Center;
        var panel = UI.Stack(circle, heading, detail);
        panel.Margin = new Thickness(0, 0, 0, 22);
        return panel;
    }

    private static StackPanel Welcome()
    {
        var icon = new Image { Source = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/icon.png")), Width = 96, Height = 96 };
        var title = UI.Text("Your TV, played from your PC", "Title");
        title.FontSize = 24;
        title.HorizontalAlignment = HorizontalAlignment.Center;
        title.Margin = new Thickness(0, 14, 0, 8);
        var detail = UI.Text("Send web videos, files, and any window to your TV over Wi-Fi, at the best quality your TV can show.", "Secondary");
        detail.TextAlignment = TextAlignment.Center;
        var panel = UI.Stack(icon, title, detail);
        panel.VerticalAlignment = VerticalAlignment.Center;
        return panel;
    }

    private StackPanel FindTV()
    {
        var c = Controller;
        UIElement status;
        if (c.Renderer is { } tv)
        {
            status = UI.Row(tv.Name, "Ready to cast", Check());
        }
        else if (c.Scanning)
        {
            status = UI.Row("Looking on your network", null, new ProgressBar { IsIndeterminate = true, Width = 60 });
        }
        else
        {
            status = UI.Row("No TV found yet",
                "Turn the TV on and join the same network. If it still hides, turn on screen sharing, DLNA, or media sharing in the TV settings, and allow AnyCast through Windows Firewall.",
                UI.Action("Scan again", c.Scan));
        }
        return UI.Stack(Header("", "Find your TV", "If Windows asks whether AnyCast can use your network, allow private networks."), UI.Card(status));
    }

    private async Task<StackPanel> Permissions()
    {
        var firewall = await Task.Run(Firewall.IsAllowed);
        var tabs = Controller.Browsers.Any(b => b.Tabs.Count > 0);
        var firewallRow = UI.Row("Windows Firewall", "Lets your TV reach AnyCast to play the stream",
            firewall ? Check() : UI.Action("Allow", async () =>
            {
                await Firewall.Allow();
                Controller.Scan();
                Go(2);
            }));
        var tabsRow = UI.Row("Browser tabs", "See your tabs and cast them in one click",
            tabs ? Check() : UI.Action("Check", Controller.RefreshTabs));
        return UI.Stack(Header("", "Two quick checks", "Both are optional. You can change them later in Settings."), UI.Card(UI.Stack(firewallRow, tabsRow)));
    }

    private static StackPanel Done()
    {
        static DockPanel Tip(string glyph, string text)
        {
            var row = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
            var icon = UI.Glyph(glyph, 16);
            icon.Width = 28;
            icon.Foreground = UI.Res<Brush>("AccentTextFillColorPrimaryBrush");
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            row.Children.Add(UI.Text(text));
            return row;
        }
        return UI.Stack(Header("", "You're all set", "Three ways to cast:"), UI.Card(UI.Stack(
            Tip("", "Double-click a tab in the list to play its video on the TV."),
            Tip("", "Drop a video, song, or photo anywhere in the window."),
            Tip("", "Use Mirror to send the window that's playing, with sound."))));
    }

    private static UIElement Check()
    {
        var glyph = UI.Glyph("", 18);
        glyph.Foreground = UI.Positive;
        return glyph;
    }
}
