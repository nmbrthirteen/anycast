using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace AnyCast;

sealed class SettingsView : ContentControl
{
    private static readonly (string Key, string Title)[] Sections =
    [
        ("general", "General"), ("quality", "Quality"), ("mirroring", "Mirroring"),
        ("power", "Power"), ("permissions", "Permissions"), ("about", "About"),
    ];

    private readonly ContentControl page = new();
    private static Prefs P => Prefs.Shared;

    public SettingsView()
    {
        var tabs = new ListBox
        {
            ItemsSource = Sections.Select(s => s.Title).ToList(),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 4),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
        };
        var panel = new FrameworkElementFactory(typeof(StackPanel));
        panel.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        tabs.ItemsPanel = new ItemsPanelTemplate(panel);
        tabs.SelectionChanged += (_, _) =>
        {
            var key = Sections[Math.Max(0, tabs.SelectedIndex)].Key;
            P.SettingsSection = key;
            Show(key);
        };
        var layout = new DockPanel();
        DockPanel.SetDock(tabs, Dock.Top);
        layout.Children.Add(tabs);
        layout.Children.Add(new ScrollViewer
        {
            Content = new Border { Child = page, MaxWidth = 640, Margin = new Thickness(24, 0, 24, 24) },
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        });
        Content = layout;
        tabs.SelectedIndex = Math.Max(0, Array.FindIndex(Sections, s => s.Key == P.SettingsSection));
    }

    private void Show(string key) => page.Content = key switch
    {
        "quality" => Quality(),
        "mirroring" => Mirroring(),
        "power" => PowerSettings(),
        "permissions" => new PermissionSettings(),
        "about" => About(),
        _ => General(),
    };

    private static StackPanel General()
    {
        var login = new CheckBox { Content = "Open at login", IsChecked = LaunchAtLogin.IsEnabled, Margin = new Thickness(0, 6, 0, 6) };
        login.Click += (_, _) => LaunchAtLogin.IsEnabled = login.IsChecked == true;
        return UI.Stack(
            UI.Section(null, null,
                login,
                UI.Toggle("Show in the system tray", nameof(Prefs.ShowInTray), P),
                UI.Action("Show welcome guide", () => new OnboardingWindow { Owner = Application.Current.MainWindow, DataContext = App.Controller }.ShowDialog())),
            UI.Section("Browser videos",
                "AnyCast pauses the video through Windows' media controls and reads where it was. Casting works without it.",
                UI.Toggle("Pause the video in the browser when casting", nameof(Prefs.PauseBrowser), P),
                UI.Toggle("Start on the TV where you left off", nameof(Prefs.ResumePosition), P, enabledBy: nameof(Prefs.PauseBrowser))),
            UI.Section("Browser extension",
                "Works in Chrome, Edge, and other Chromium browsers. Click its icon on any tab to send that tab's video and sound to the TV.",
                UI.Row("1. Open", null, UI.Text("chrome://extensions or edge://extensions", "Secondary")),
                UI.Row("2. Turn on", null, UI.Text("Developer mode", "Secondary")),
                UI.Row("3. Click", null, UI.Text("Load unpacked, then pick the folder", "Secondary")),
                UI.Action("Show extension folder", Extension.RevealFolder)),
            UI.Section("Keyboard", null,
                UI.Row("Play or pause", null, UI.Text("Space", "Secondary")),
                UI.Row("Cast front browser tab", null, UI.Text("Tray icon", "Secondary"))));
    }

    private static StackPanel Quality()
    {
        var sections = UI.Stack(
            UI.Section(null,
                "AnyCast always sends the original stream when your TV supports it. Video it can't play is converted to H.264 at 20 Mbps or more. Sound in videos becomes AAC at 320 kbps, and songs become MP3 at 320 kbps. Mirroring sends sound as AAC at 256 kbps.",
                UI.Row("Highest resolution", null, UI.Choice(nameof(Prefs.MaxHeight), P, ("720p", 720), ("1080p", 1080), ("4K", 2160), ("No limit", 0))),
                UI.Toggle("TV can play HEVC (H.265)", nameof(Prefs.PlaysHEVC), P)));
        if (App.Controller.Renderer is { } tv)
        {
            sections.Children.Add(UI.Section("Your TV", null,
                UI.Row("Name", null, UI.Text(tv.Name, "Secondary")),
                UI.Row("Model", null, UI.Text(tv.Model.Length == 0 ? "Unknown" : tv.Model, "Secondary")),
                UI.Row("Address", null, UI.Text(tv.Host, "Secondary"))));
        }
        return sections;
    }

    private static StackPanel Mirroring()
    {
        var bitrate = new Slider { Minimum = 4, Maximum = 40, TickFrequency = 2, IsSnapToTickEnabled = true, Width = 200, VerticalAlignment = VerticalAlignment.Center };
        bitrate.SetBinding(System.Windows.Controls.Primitives.RangeBase.ValueProperty, new Binding(nameof(Prefs.MirrorBitrate)) { Source = P, Mode = BindingMode.TwoWay });
        var label = UI.Text("", "Secondary");
        label.Width = 64;
        label.TextAlignment = TextAlignment.Right;
        label.SetBinding(TextBlock.TextProperty, new Binding(nameof(Prefs.MirrorBitrate)) { Source = P, StringFormat = "{0} Mbps" });
        var bitrateControl = new StackPanel { Orientation = Orientation.Horizontal };
        bitrateControl.Children.Add(bitrate);
        bitrateControl.Children.Add(label);
        return UI.Stack(
            UI.Section(null,
                "TVs hold a few seconds of video before they play. Low delay briefly speeds up the stream so the TV catches up to the shortest buffer it can hold without stuttering.",
                UI.Toggle("Low delay", nameof(Prefs.LowLatency), P)),
            UI.Section(null,
                "Higher bitrate looks sharper but needs a strong Wi-Fi signal at the TV. Lower it if the picture stutters.",
                UI.Row("Frame rate", null, UI.Choice(nameof(Prefs.MirrorFPS), P, ("30 fps", 30), ("60 fps", 60))),
                UI.Row("Bitrate", null, bitrateControl),
                UI.Row("Encoder", null, UI.Text(Encoders.Label, "Secondary"))),
            UI.Section(null, null,
                UI.Toggle("Send sound to the TV", nameof(Prefs.MirrorAudio), P),
                UI.Toggle("Mute this PC while mirroring", nameof(Prefs.MuteMac), P, enabledBy: nameof(Prefs.MirrorAudio)),
                UI.Toggle("Show the mouse pointer", nameof(Prefs.MirrorCursor), P)));
    }

    private static StackPanel PowerSettings()
    {
        var files = UI.Text("", "Secondary");
        var mirroring = UI.Text("", "Secondary");
        var toggle = UI.Toggle("Keep casting with the lid closed", nameof(Prefs.LidClosed), P);
        void Update() => files.Text = mirroring.Text = P.LidClosed ? "PC stays awake, even with the lid closed" : "PC stays awake while the lid is open";
        toggle.Click += (_, _) => Update();
        Update();
        return UI.Stack(
            UI.Section(null,
                "While casting, AnyCast sets your power plan's \"When I close the lid\" action to Do nothing, and puts it back when casting stops or AnyCast quits. Works on battery too, but plug in for long sessions so the battery doesn't run out.",
                toggle),
            UI.Section("How sleep works", null,
                UI.Row("Direct from web", null, UI.Text("PC can sleep", "Secondary")),
                UI.Row("Files and relayed videos", null, files),
                UI.Row("Mirroring", null, mirroring)));
    }

    private static StackPanel About()
    {
        var updater = App.Updater;
        var auto = UI.Toggle("Install updates automatically", nameof(Prefs.AutoUpdate), P);
        var status = UI.Text("", "Secondary");
        status.SetBinding(TextBlock.TextProperty, new Binding(nameof(Updater.Status)) { Source = updater });
        var check = UI.Action("Check now", () => _ = updater.Check(installAutomatically: false));
        check.SetBinding(UIElement.IsEnabledProperty, new Binding(nameof(Updater.IsChecking)) { Source = updater, Converter = UI.Res<IValueConverter>("Not") });
        var restart = UI.Action("Restart to update", updater.Install, primary: true);
        restart.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(Updater.IsReady)) { Source = updater, Converter = UI.Res<IValueConverter>("Visible") });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(restart);
        buttons.Children.Add(check);
        restart.Margin = new Thickness(0, 0, 8, 0);

        var tools = UI.Text("", "Secondary");
        tools.SetBinding(TextBlock.TextProperty, new Binding(nameof(ToolStatus.Summary)) { Source = ToolStatus.Shared });

        var header = new DockPanel();
        var icon = new Image { Source = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/icon.png")), Width = 64, Height = 64, Margin = new Thickness(0, 0, 16, 0) };
        DockPanel.SetDock(icon, Dock.Left);
        header.Children.Add(icon);
        header.Children.Add(UI.Stack(
            UI.Text("AnyCast", "Title"),
            UI.Text($"Version {Updater.CurrentVersion}", "Secondary"),
            UI.Text("Plays web videos, files, and your screen on any DLNA TV, at the best quality the TV supports.", "Secondary")));

        return UI.Stack(
            UI.Section(null, null, header),
            UI.Section("Updates", null, auto, UI.Row("Status", null, buttons), status),
            UI.Section("Video tools", "AnyCast downloads these once, about 120 MB, and keeps yt-dlp up to date.",
                UI.Row("ffmpeg and yt-dlp", null, tools)),
            UI.Section(null, null, UI.Action("Show log", () => Shell.Reveal(Paths.Log))));
    }
}

// Windows asks for far fewer permissions than macOS. What's left: the firewall rule that lets the TV reach AnyCast,
// and the one-time driver install for the TV screen.
sealed class PermissionSettings : ContentControl
{
    public PermissionSettings()
    {
        Loaded += async (_, _) => await Refresh();
    }

    private async Task Refresh()
    {
        var firewall = await Task.Run(Firewall.IsAllowed);
        var driver = await Task.Run(() => ParsecVdd.IsInstalled);
        Content = UI.Stack(
            UI.Section(null, "Windows remembers these choices. You only answer each one once.",
                Row("Windows Firewall", "Lets your TV find AnyCast and fetch the stream", firewall, "Allow", async () =>
                {
                    await Firewall.Allow();
                    await Refresh();
                    App.Controller.Scan();
                }),
                Row("TV screen driver", "A virtual screen for Send to TV. Installs Parsec's signed display driver.", driver, "Install", async () =>
                {
                    try { await ParsecVdd.Install(); }
                    catch (Failure error) { App.Controller.Message = error.Message; }
                    await Refresh();
                })));
    }

    private static DockPanel Row(string title, string detail, bool allowed, string action, Func<Task> run)
    {
        UIElement trailing;
        if (allowed)
        {
            var done = new StackPanel { Orientation = Orientation.Horizontal };
            var glyph = UI.Glyph("");
            glyph.Foreground = UI.Positive;
            glyph.Margin = new Thickness(0, 0, 6, 0);
            done.Children.Add(glyph);
            done.Children.Add(new TextBlock { Text = "Allowed", Foreground = UI.Positive, VerticalAlignment = VerticalAlignment.Center });
            trailing = done;
        }
        else
        {
            trailing = UI.Action(action, () => _ = run());
        }
        return UI.Row(title, detail, trailing);
    }
}
