using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AnyCast;

sealed record SidebarEntry(string Key, string Title, string Glyph = "", ImageSource? Image = null, string? Badge = null)
{
    public bool IsHeader => Key.Length == 0;
    public bool IsSelectable => !IsHeader;
}

public partial class MainWindow : Window
{
    private readonly Dictionary<string, FrameworkElement> pages = [];
    private bool rebuilding;
    private CastController Controller => (CastController)DataContext;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            Controller.PropertyChanged += ControllerChanged;
            Prefs.Shared.PropertyChanged += PrefsChanged;
            RebuildSidebar();
            UpdateTVIcon();
            Controller.RefreshTabs();
            if (!Prefs.Shared.Onboarded) new OnboardingWindow { Owner = this, DataContext = Controller }.ShowDialog();
        };
        Closed += (_, _) =>
        {
            Controller.PropertyChanged -= ControllerChanged;
            Prefs.Shared.PropertyChanged -= PrefsChanged;
        };
        Activated += (_, _) => Controller.RefreshTabs();
        DragEnter += (_, e) => DropOverlay.Visibility = HasFile(e) ? Visibility.Visible : Visibility.Collapsed;
        DragLeave += (_, _) => DropOverlay.Visibility = Visibility.Collapsed;
        Drop += (_, e) =>
        {
            DropOverlay.Visibility = Visibility.Collapsed;
            if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files) Controller.CastFile(files[0]);
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Space && Keyboard.FocusedElement is not TextBox && Controller.CanPause)
            {
                Controller.TogglePause();
                e.Handled = true;
            }
        };
    }

    private static bool HasFile(DragEventArgs e) => e.Data.GetDataPresent(DataFormats.FileDrop);

    private void ControllerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CastController.Browsers)) RebuildSidebar();
        if (e.PropertyName is nameof(CastController.Renderer) or nameof(CastController.Scanning)) UpdateTVIcon();
    }

    private void PrefsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Prefs.Sidebar) && !rebuilding) Select(Prefs.Shared.Sidebar);
    }

    private void UpdateTVIcon()
    {
        TVIcon.Foreground = Controller.Renderer is null ? (Brush)FindResource("TextFillColorSecondaryBrush") : Brushes.MediumSeaGreen;
    }

    private void RebuildSidebar()
    {
        rebuilding = true;
        var entries = new List<SidebarEntry>();
        if (Controller.Browsers.Count > 0)
        {
            entries.Add(new SidebarEntry("", "Browsers"));
            entries.AddRange(Controller.Browsers.Select(b => new SidebarEntry($"browser:{b.Name}", b.Name, b.Icon is null ? "\uE774" : "", b.Icon, b.Tabs.Count.ToString())));
        }
        entries.Add(new SidebarEntry("", "More ways to cast"));
        entries.Add(new SidebarEntry("link", "Video link", "\uE71B"));
        entries.Add(new SidebarEntry("files", "Files", "\uE8B7"));
        entries.Add(new SidebarEntry("mirror", "Mirror", "\uEC15"));
        entries.Add(new SidebarEntry("", "AnyCast"));
        entries.Add(new SidebarEntry("settings", "Settings", "\uE713"));
        Sidebar.ItemsSource = entries;
        var wanted = Prefs.Shared.Sidebar;
        if (!entries.Any(e => e.Key == wanted)) wanted = entries.FirstOrDefault(e => e.Key.StartsWith("browser:"))?.Key ?? "link";
        rebuilding = false;
        Select(wanted);
    }

    private void Select(string key)
    {
        var entries = (List<SidebarEntry>)Sidebar.ItemsSource;
        var entry = entries.FirstOrDefault(e => e.Key == key);
        if (entry is null) return;
        if (Sidebar.SelectedItem is SidebarEntry current && current.Key == key) ShowPage(key);
        else Sidebar.SelectedItem = entry;
    }

    private void SidebarChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Sidebar.SelectedItem is not SidebarEntry { IsSelectable: true } entry) return;
        if (!rebuilding) Prefs.Shared.Sidebar = entry.Key;
        ShowPage(entry.Key);
    }

    private void ShowPage(string key)
    {
        FrameworkElement page;
        (string Title, string Subtitle) heading;
        if (key.StartsWith("browser:"))
        {
            var browser = Controller.Browsers.FirstOrDefault(b => $"browser:{b.Name}" == key);
            if (browser is null) return;
            page = new TabsView(browser);
            heading = (browser.Name, browser.Tabs.Count > 0 ? "Double-click a tab to play its video on your TV" : "");
        }
        else
        {
            if (!pages.TryGetValue(key, out page!))
            {
                page = key switch
                {
                    "files" => new FilesView(),
                    "mirror" => new MirrorView(),
                    "settings" => new SettingsView(),
                    _ => new LinkView(),
                };
                pages[key] = page;
            }
            heading = key switch
            {
                "files" => ("Files", ""),
                "mirror" => ("Mirror", "Sound is included, at up to 1080p."),
                "settings" => ("Settings", ""),
                _ => ("Video link", ""),
            };
        }
        page.DataContext = Controller;
        Page.Content = page;
        PageTitle.Text = heading.Title;
        PageSubtitle.Text = heading.Subtitle;
        PageSubtitle.Visibility = heading.Subtitle.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowTVMenu(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = TVButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        if (Controller.Renderers.Count == 0)
            menu.Items.Add(new MenuItem { Header = Controller.Scanning ? "Looking for TVs" : "No TV found", IsEnabled = false });
        foreach (var tv in Controller.Renderers)
        {
            var item = new MenuItem { Header = tv.Name, IsCheckable = true, IsChecked = Controller.Renderer?.Id == tv.Id };
            item.Click += (_, _) => Controller.SelectedID = tv.Id;
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var scan = new MenuItem { Header = "Scan again" };
        scan.Click += (_, _) => Controller.Scan();
        menu.Items.Add(scan);
        menu.IsOpen = true;
    }

    private void Refresh(object sender, RoutedEventArgs e) => Controller.RefreshTabs();

    private void OpenSettings(object sender, RoutedEventArgs e) => Prefs.Shared.Sidebar = "settings";

    // Closing the window keeps AnyCast running in the tray, like closing the Mac window keeps the menu bar item.
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!Prefs.Shared.ShowInTray)
        {
            App.Quit();
            return;
        }
        base.OnClosing(e);
    }
}
