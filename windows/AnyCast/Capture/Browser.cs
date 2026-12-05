using System.Windows.Automation;
using System.Windows.Media;
using Windows.Media.Control;

namespace AnyCast;

sealed record BrowserTab(string Browser, int Window, int Index, IntPtr Hwnd, Uri? Url, string Title, bool IsActive)
{
    public string Id => $"{Browser}-{Window}-{Index}-{Title}";
    public string Host => Url?.Host.Replace("www.", "") ?? "";
}

sealed record Browser(string Name, string Exe, ImageSource? Icon, List<BrowserTab> Tabs);

// The Mac version reads tabs with AppleScript. On Windows the same list comes from UI Automation, which every
// Chromium browser and Firefox expose: tab titles for every tab, and the address bar for the tab in front.
sealed class BrowserWatcher
{
    private static readonly (string Exe, string Name)[] Known =
    [
        ("chrome", "Google Chrome"),
        ("msedge", "Microsoft Edge"),
        ("brave", "Brave"),
        ("vivaldi", "Vivaldi"),
        ("opera", "Opera"),
        ("arc", "Arc"),
        ("firefox", "Firefox"),
    ];

    public string? LastBrowser { get; private set; }

    public BrowserWatcher(ForegroundWatcher foreground)
    {
        LastBrowser = Running().FirstOrDefault().Name;
        foreground.Activated += pid =>
        {
            if (Desktop.ExeName(pid) is { } exe && NameFor(exe) is { } name) LastBrowser = name;
        };
    }

    public static string? NameFor(string exe) => Known.FirstOrDefault(k => k.Exe == exe).Name;
    public static string? ExeFor(string name) => Known.FirstOrDefault(k => k.Name == name).Exe;

    private static List<(string Exe, string Name, List<AppWindow> Windows)> Running()
    {
        var windows = Desktop.Windows();
        return Known.Select(k => (k.Exe, k.Name, Windows: windows.Where(w => Desktop.ExeName(w.Pid) == k.Exe && !w.Cloaked).ToList()))
            .Where(b => b.Windows.Count > 0).ToList();
    }

    public async Task<List<Browser>> Browsers()
    {
        var running = Running();
        var result = await Task.Run(() => running.Select(b =>
        {
            var tabs = b.Windows.SelectMany((w, i) => Tabs(b.Name, i + 1, w.Handle)).ToList();
            return new Browser(b.Name, b.Exe, null, tabs);
        }).ToList());
        result = result.Select(b => b with { Icon = Icons.ForExe(b.Exe, running.First(r => r.Exe == b.Exe).Windows[0].Pid) }).ToList();
        if (LastBrowser is { } last && result.FindIndex(b => b.Name == last) is var index and > 0)
        {
            var browser = result[index];
            result.RemoveAt(index);
            result.Insert(0, browser);
        }
        return result;
    }

    public async Task<BrowserTab> ActiveTab()
    {
        if (LastBrowser is not { } browser) throw new Failure("Open the video in your browser first");
        var window = Running().FirstOrDefault(b => b.Name == browser).Windows?.FirstOrDefault()
            ?? throw new Failure($"{browser} has no open windows");
        var tabs = await Task.Run(() => Tabs(browser, 1, window.Handle));
        return tabs.FirstOrDefault(t => t.IsActive) ?? tabs.FirstOrDefault() ?? throw new Failure($"{browser} has no open tabs");
    }

    // A tab's address is only readable while it's in front, so casting a background tab brings it forward first.
    public async Task<Uri> Url(BrowserTab tab)
    {
        if (tab.Url is { } url) return url;
        await BringToFront(tab);
        await Task.Delay(300);
        return await Task.Run(() => AddressBar(AutomationElement.FromHandle(tab.Hwnd)))
            ?? throw new Failure($"Couldn't read the address of \"{tab.Title}\". Open it in {tab.Browser} and try again.");
    }

    public async Task BringToFront(BrowserTab tab)
    {
        Desktop.Activate(tab.Hwnd);
        await Task.Run(() =>
        {
            try
            {
                var items = TabItems(AutomationElement.FromHandle(tab.Hwnd));
                if (tab.Index - 1 < items.Count && items[tab.Index - 1].TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern))
                    ((SelectionItemPattern)pattern).Select();
            }
            catch (Exception error) { Log.Write($"select tab failed: {error.Message}"); }
        });
    }

    // Browsers report the playing video to Windows' media controls, which can pause it and tell where it was.
    public async Task<double?> PauseVideo(BrowserTab tab)
    {
        try
        {
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            var exe = ExeFor(tab.Browser) ?? "";
            var sessions = manager.GetSessions().ToList();
            var session = sessions.FirstOrDefault(s => s.SourceAppUserModelId.Contains(exe, StringComparison.OrdinalIgnoreCase)
                    && s.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                ?? sessions.FirstOrDefault(s => s.SourceAppUserModelId.Contains(exe, StringComparison.OrdinalIgnoreCase));
            if (session is null) return null;
            var timeline = session.GetTimelineProperties();
            var position = timeline.Position;
            if (session.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                position += DateTimeOffset.Now - timeline.LastUpdatedTime;
            await session.TryPauseAsync();
            return position.TotalSeconds;
        }
        catch (Exception error)
        {
            Log.Write($"pause video failed: {error.Message}");
            return null;
        }
    }

    private static List<BrowserTab> Tabs(string browser, int window, IntPtr hwnd)
    {
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            var items = TabItems(root);
            var activeUrl = AddressBar(root);
            return items.Select((item, i) =>
            {
                var selected = item.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern) && ((SelectionItemPattern)pattern).Current.IsSelected;
                var title = item.Current.Name;
                return new BrowserTab(browser, window, i + 1, hwnd, selected ? activeUrl : null, title.Length == 0 ? "Untitled" : title, selected);
            }).ToList();
        }
        catch (Exception error)
        {
            Log.Write($"reading {browser} tabs failed: {error.Message}");
            return [];
        }
    }

    private static List<AutomationElement> TabItems(AutomationElement root) =>
        root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem))
            .Cast<AutomationElement>().ToList();

    private static Uri? AddressBar(AutomationElement root)
    {
        var edit = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
        if (edit is null || !edit.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)) return null;
        var text = ((ValuePattern)pattern).Current.Value.Trim();
        if (text.Length == 0 || text.Contains(' ')) return null;
        if (!text.Contains("://")) text = "https://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var url) && url.Scheme.StartsWith("http") ? url : null;
    }
}

static class Icons
{
    private static readonly Dictionary<string, ImageSource?> Cache = [];

    public static ImageSource? ForExe(string exe, int pid)
    {
        if (Cache.TryGetValue(exe, out var cached)) return cached;
        ImageSource? image = null;
        if (Desktop.ExePath(pid) is { } path) image = ForFile(path);
        return Cache[exe] = image;
    }

    public static ImageSource? ForFile(string path)
    {
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon is null) return null;
            var source = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(icon.Handle, System.Windows.Int32Rect.Empty,
                System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch (Exception) { return null; }
    }
}
