using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AnyCast;

sealed partial class CastController : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Renderer), nameof(TVLabel), nameof(HasTV))]
    private List<Renderer> renderers = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Renderer), nameof(TVLabel), nameof(HasTV))]
    private string? selectedID = Store.Get<string?>("selectedTV", null);

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(TVLabel))] private bool scanning;
    [ObservableProperty] private string? working;
    [ObservableProperty] private string? message;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSeek), nameof(CanPause), nameof(IsCasting), nameof(CurrentTime))]
    private CastPlan? plan;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsPlaying))] private string tvState = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CurrentTime))] private double position;
    [ObservableProperty] private double duration;
    [ObservableProperty] private double volume;
    [ObservableProperty] private List<MirrorTarget> mirrorTargets = [];
    [ObservableProperty] private List<Browser> browsers = [];
    [ObservableProperty] private List<PlayingApp> playingApps = [];
    [ObservableProperty] private List<PlayingApp> otherApps = [];
    [ObservableProperty] private bool tvScreenOn;
    [ObservableProperty] private bool loadingTabs;
    [ObservableProperty] private List<string> recentFiles = [.. Store.GetList("recentFiles")];

    [ObservableProperty] private Dictionary<MirrorTarget, ImageSource> thumbnails = [];

    public readonly ScreenMirror Mirror = new();
    public readonly ForegroundWatcher Foreground = new();
    public readonly BrowserWatcher Browser;
    public readonly TVScreen TVScreen = new();
    public readonly MediaDetector Media = new();
    public SentWindow? SentWindow;
    public DateTime? LastDisplayChange;
    public List<DateTime> CaptureRestarts = [];
    public double LatencyTarget = 1.5;
    public bool PhysicalScreenWasOn = true;
    public double LastTVPosition;
    public int TVPositionRepeats;
    public CancellationTokenSource? RestoreTask;
    public Task? RestoreRunning;
    public CancellationTokenSource? RestartTask;
    public bool HandledLaunchArguments;
    private readonly MediaServer server = new();
    private readonly Power power = new();
    private readonly TabCastServer tabServer = new();
    private int emptyScans;
    private double offset;
    private bool hasPlayed;
    private DateTime castStarted = DateTime.UtcNow;
    private CancellationTokenSource? pollTask;
    private CancellationTokenSource? runTask;
    private CancellationTokenSource? seekTask;
    private CancellationTokenSource? volumeTask;

    private static Prefs P => Prefs.Shared;

    public Renderer? Renderer => Renderers.FirstOrDefault(r => r.Id == SelectedID) ?? Renderers.FirstOrDefault();
    public bool HasTV => Renderer is not null;
    public string TVLabel => Renderer?.Name ?? (Scanning ? "Looking for TV" : "No TV");
    public bool IsPlaying => TvState is "PLAYING" or "TRANSITIONING";
    public bool CanSeek => Plan is { Duration: > 0, Kind: not MediaKind.Image };
    public bool CanPause => Plan is { Mode: not CastMode.Mirror and not CastMode.Tab };
    public bool IsCasting => Plan is not null;
    private DLNAClient? Client => Renderer is { } r ? new DLNAClient(r) : null;
    private TVProfile Profile => new(P.MaxHeight, P.PlaysHEVC);

    public CastController()
    {
        Browser = new BrowserWatcher(Foreground);
        try { server.Start(); } catch (Failure error) { Message = error.Message; }
        PCAudio.RestoreAfterCrash();
        Mirror.Stopped += MirrorStopped;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => App.OnMain(ScreensChanged);
        tabServer.Session += session => App.OnMain(() => CastTabStream(session));
        tabServer.Start();
        Extension.Install();
        _ = SetUpTools();
        Scan();
        Media.Changed += RefreshPlaying;
        Media.Start();
        RefreshPlaying();
    }

    private static async Task SetUpTools()
    {
        try { await ToolInstaller.EnsureInstalled(); } catch (Exception error) { Log.Write($"tools: {error.Message}"); }
        await ToolInstaller.UpdateYtdlpIfDue();
    }

    partial void OnSelectedIDChanged(string? value) => Store.Set("selectedTV", value);

    public void Scan()
    {
        if (Scanning) return;
        Scanning = true;
        _ = ScanNow();
    }

    private async Task ScanNow()
    {
        Renderers = await TVDiscovery.Find();
        if (!Renderers.Any(r => r.Id == SelectedID))
            SelectedID = Renderers.FirstOrDefault(r => r.Name == Store.Get("selectedTVName", ""))?.Id ?? Renderers.FirstOrDefault()?.Id;
        if (Renderer?.Name is { } name) Store.Set("selectedTVName", name);
        Scanning = false;
        if (Renderers.Count == 0 && emptyScans < 3)
        {
            emptyScans++;
            await Task.Delay(3000);
            Scan();
            return;
        }
        emptyScans = 0;
        if (Renderers.Count == 0)
        {
            Message = await TVDiscovery.KnownTVIsStuck()
                ? "No TV found. Your TV is on the network but stopped accepting casts. Unplug it for 10 seconds, then scan again."
                : Firewall.IsAllowed()
                    ? "No TV found. Check the TV is on and on the same network, then scan again."
                    : "No TV found. Windows Firewall may be hiding it. Allow AnyCast in Settings, Permissions, then scan again.";
        }
        else if (Message?.StartsWith("No TV") == true)
        {
            Message = null;
        }
        Log.Write($"scan found {string.Join(", ", Renderers.Select(r => $"{r.Name} {r.Id}"))}");
        if (Client is { } client)
        {
            try { Volume = await client.Volume(); } catch (Exception) { }
        }
        HandleLaunchArguments();
    }

    public void RefreshTabs()
    {
        if (LoadingTabs) return;
        LoadingTabs = true;
        _ = RefreshTabsNow();
    }

    private async Task RefreshTabsNow()
    {
        try { Browsers = await Browser.Browsers(); }
        finally { LoadingTabs = false; }
    }

    public void CastCurrentTab() => Run("Getting the video from your browser", async cancel => await CastTabNow(await Browser.ActiveTab(), cancel));

    public void Cast(BrowserTab tab) =>
        Run($"Getting the video from {(tab.Host.Length > 0 ? tab.Host : "the tab")}", cancel => CastTabNow(tab, cancel));

    private async Task CastTabNow(BrowserTab tab, CancellationToken cancel)
    {
        var url = await Browser.Url(tab);
        CastPlan plan;
        try
        {
            plan = await Planner.PlanWeb(url, Profile, cancel);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Log.Write($"extract failed ({error.Message}), mirroring {tab.Browser}");
            await Browser.BringToFront(tab);
            var pid = Native.ProcessId(tab.Hwnd);
            if (pid != 0) await MirrorWindow(new PlayingApp(tab.Browser, BrowserWatcher.ExeFor(tab.Browser) ?? "", pid), cancel);
            else await MirrorWithPicker(cancel);
            Message = $"This site locks its video, so AnyCast is mirroring the {tab.Browser} window. Make the video full screen for the best picture.";
            return;
        }
        var position = P.PauseBrowser ? await Browser.PauseVideo(tab) : null;
        await Cast(plan with { StartAt = P.ResumePosition ? position ?? 0 : 0 }, cancel);
    }

    public void CastLink(string text)
    {
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var url) || !url.Scheme.StartsWith("http"))
        {
            Message = "That doesn't look like a web link";
            return;
        }
        Run("Getting the video from the link", async cancel => await Cast(await Planner.PlanWeb(url, Profile, cancel), cancel));
    }

    public void CastFile(string path)
    {
        RecentFiles = [.. new[] { path }.Concat(RecentFiles.Where(f => f != path)).Take(8)];
        Store.SetList("recentFiles", RecentFiles);
        Run($"Preparing {Path.GetFileName(path)}", async cancel => await Cast(await Planner.PlanFile(path, Profile), cancel));
    }

    public void UseFallback()
    {
        if (Plan is not { Fallback: { } fallback } plan) return;
        var retry = plan with { Mode = fallback.Mode, Source = fallback.Source, Fallback = null, StartAt = Math.Max(plan.StartAt, CurrentTime) };
        Run("Retrying through your PC", cancel => Cast(retry, cancel));
    }

    public double CurrentTime => (Plan?.SeeksByRestart == true ? offset : 0) + Position;

    public void TogglePause()
    {
        if (!CanPause || Client is not { } client) return;
        var playing = IsPlaying;
        TvState = playing ? "PAUSED_PLAYBACK" : "PLAYING";
        _ = Transport(playing ? client.Pause() : client.Play());
    }

    public void Seek(double seconds)
    {
        if (Plan is not { } plan || Client is not { } client) return;
        if (plan.SeeksByRestart)
        {
            Run($"Jumping to {DLNAClient.Format(seconds)}", cancel => Cast(plan with { StartAt = seconds }, cancel));
        }
        else
        {
            Position = seconds;
            _ = Transport(client.Seek(seconds));
        }
    }

    private async Task Transport(Task action)
    {
        try { await action; } catch (Exception error) { TransportFailed(error); }
    }

    private void TransportFailed(Exception error)
    {
        Log.Write($"transport error: {error.Message}");
        if (error is not UPnPError { Code: 716 } || Plan is not { } plan)
        {
            Message = error.Message;
            return;
        }
        Reconnect(plan with { StartAt = CurrentTime });
    }

    public void Reconnect(CastPlan plan) => Run("Reconnecting to the TV", cancel => Cast(plan, cancel), continuing: true);

    public void SetVolume(double value)
    {
        Volume = value;
        volumeTask?.Cancel();
        var cancel = (volumeTask = new CancellationTokenSource()).Token;
        var client = Client;
        _ = Task.Run(async () =>
        {
            await Task.Delay(150, cancel);
            if (client is not null) await client.SetVolume((int)value);
        }, cancel).ContinueWith(t =>
        {
            if (t.Exception?.InnerException is { } error) App.OnMain(() => TransportFailed(error));
        });
    }

    public void Stop()
    {
        runTask?.Cancel();
        Working = null;
        pollTask?.Cancel();
        if (Client is { } client) _ = Transport(client.Stop());
        EndSession();
    }

    // A TV left playing a stream that vanished keeps waiting on it, and takes about 20 seconds to accept the next cast.
    public void Shutdown()
    {
        if (Plan is not null && Client is { } client) Task.Run(client.Stop).Wait(TimeSpan.FromSeconds(1.5));
        TVScreen.TurnOff();
        PCAudio.Restore();
        server.Clear();
        Mirror.Stop();
        power.AllowSleep();
        Media.Stop();
    }

    private void EndSession()
    {
        pollTask?.Cancel();
        seekTask?.Cancel();
        LeaveTVScreen();
        RestartTask?.Cancel();
        CaptureRestarts = [];
        LastDisplayChange = null;
        PCAudio.Restore();
        Mirror.Speed = 1;
        server.Clear();
        Mirror.Stop();
        power.AllowSleep();
        Plan = null;
        TvState = "";
        Position = 0;
    }

    // `continuing` keeps a pending capture restart, for steps like reconnecting.
    public void Run(string status, Func<CancellationToken, Task> work, bool continuing = false)
    {
        if (Renderer is null)
        {
            Message = "No TV selected. Scan for your TV first.";
            return;
        }
        if (!continuing) RestartTask?.Cancel();
        Working = status;
        Message = null;
        runTask?.Cancel();
        var source = runTask = new CancellationTokenSource();
        _ = RunNow(status, work, source);
    }

    private async Task RunNow(string status, Func<CancellationToken, Task> work, CancellationTokenSource source)
    {
        var cancel = source.Token;
        try
        {
            if (!ToolInstaller.IsComplete)
            {
                Working = "Waiting for the video tools to finish downloading";
                try { await ToolInstaller.EnsureInstalled(); }
                catch (Exception)
                {
                    Working = null;
                    return;
                }
                Working = status;
            }
            await work(cancel);
        }
        catch (Exception error)
        {
            if (cancel.IsCancellationRequested) return;
            if (error is OperationCanceledException)
            {
                Working = null;
                return;
            }
            Log.Write($"error: {error.Message}");
            Message = error.Message;
            if (Plan is null) EndSession();
        }
        if (!cancel.IsCancellationRequested) Working = null;
    }

    public async Task Cast(CastPlan plan, CancellationToken cancel)
    {
        if (Renderer is not { } renderer || Client is not { } client) return;
        cancel.ThrowIfCancellationRequested();
        if (Tools.FFmpeg is null && plan.Source.NeedsFFmpeg)
            throw new Failure("AnyCast's video tools are missing. Check your internet connection, then try again.");
        pollTask?.Cancel();
        seekTask?.Cancel();
        RestartTask?.Cancel();
        server.Clear();
        if (plan.Source is not Source.Live)
        {
            Mirror.Stop();
            LeaveTVScreen();
        }
        if (plan.Source is not Source.Remote) server.Start();

        offset = plan.SeeksByRestart ? plan.StartAt : 0;
        MediaItem item;
        switch (plan.Source)
        {
            case Source.Remote remote:
                item = new MediaItem(remote.Url, plan.Title, remote.Mime, plan.Kind, false);
                break;
            case Source.File file:
                var ext = Path.GetExtension(file.Path).TrimStart('.').ToLowerInvariant();
                item = new MediaItem(server.Publish(new Content.FileContent(file.Path, file.Mime), ext, renderer.Host), plan.Title, file.Mime, plan.Kind, false);
                break;
            case Source.Pipeline pipeline:
                var start = offset;
                var served = server.Publish(new Content.StreamContent(pipeline.Mime, false, () => new FFmpegProducer(pipeline.Arguments(start))), pipeline.Ext, renderer.Host);
                item = new MediaItem(served, plan.Title, pipeline.Mime, plan.Kind, true);
                break;
            case Source.Live live:
                item = new MediaItem(server.Publish(new Content.StreamContent("video/mpeg", true, live.Make), "ts", renderer.Host), plan.Title, "video/mpeg", MediaKind.Video, true);
                break;
            default:
                return;
        }

        if (plan.Source is Source.Remote) power.AllowSleep();
        else
        {
            try { power.KeepAwake(P.LidClosed); } catch (Failure error) { Message = error.Message; }
        }

        Working = $"Starting on {renderer.Name}";
        Log.Write($"cast {plan.Title} mode={plan.Mode} url={item.Url.AbsoluteUri[..Math.Min(120, item.Url.AbsoluteUri.Length)]} start={plan.StartAt}");
        try
        {
            await client.Load(item, cancel);
            cancel.ThrowIfCancellationRequested();
        }
        catch (Exception)
        {
            if (!cancel.IsCancellationRequested) EndSession();
            throw;
        }
        Plan = plan;
        LatencyTarget = 1.5;
        TVPositionRepeats = 0;
        Duration = plan.Duration;
        Position = 0;
        hasPlayed = false;
        castStarted = DateTime.UtcNow;
        TvState = "TRANSITIONING";
        if (!plan.SeeksByRestart && plan.StartAt > 5) StartSeekWhenReady(client, plan.StartAt);
        StartPolling(client);
    }

    private void StartSeekWhenReady(DLNAClient client, double seconds)
    {
        seekTask?.Cancel();
        var cancel = (seekTask = new CancellationTokenSource()).Token;
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < 20; i++)
            {
                await Task.Delay(500, cancel);
                try
                {
                    if (await client.TransportState() == "PLAYING")
                    {
                        await client.Seek(seconds);
                        return;
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException) { }
            }
        }, cancel);
    }

    private void StartPolling(DLNAClient client)
    {
        pollTask?.Cancel();
        var cancel = (pollTask = new CancellationTokenSource()).Token;
        _ = Poll(client, cancel);
    }

    private async Task Poll(DLNAClient client, CancellationToken cancel)
    {
        var lastAnswer = DateTime.UtcNow;
        while (!cancel.IsCancellationRequested)
        {
            try { await Task.Delay(1000, cancel); } catch (OperationCanceledException) { return; }
            if (Plan is null) return;
            string state;
            try { state = await client.TransportState(); }
            catch (Exception)
            {
                if (cancel.IsCancellationRequested) return;
                if (DateTime.UtcNow - lastAnswer > TimeSpan.FromSeconds(20))
                {
                    Log.Write("tv stopped answering");
                    Message = $"Lost the connection to {client.Renderer.Name}. Check the TV is on, then cast again.";
                    EndSession();
                    return;
                }
                continue;
            }
            if (cancel.IsCancellationRequested) return;
            lastAnswer = DateTime.UtcNow;
            if (state != TvState) Log.Write($"tv state {state} at {(int)CurrentTime}s");
            TvState = state;
            (double Position, double Duration)? info;
            try { info = await client.Position(); } catch (Exception) { info = null; }
            if (cancel.IsCancellationRequested) return;
            if (info is { } i)
            {
                Position = i.Position;
                if (Plan?.Mode == CastMode.Mirror && i.Position > 0) TuneMirrorLatency(i.Position);
                if (Duration == 0 && i.Duration > 0) Duration = i.Duration;
                if (state == "PLAYING" && i.Position > 0) hasPlayed = true;
            }
            if (state is not ("STOPPED" or "NO_MEDIA_PRESENT")) continue;
            // Screen changes can stall the stream long enough for the TV to give up, so reconnect once instead of ending.
            if (hasPlayed && Plan is { Mode: CastMode.Mirror } mirrorPlan && Working is null
                && LastDisplayChange is { } changed && DateTime.UtcNow - changed < TimeSpan.FromSeconds(30))
            {
                Log.Write("tv stopped after a screen change, reconnecting");
                LastDisplayChange = null;
                Reconnect(mirrorPlan);
                return;
            }
            if (hasPlayed)
            {
                EndSession();
                return;
            }
            if (DateTime.UtcNow - castStarted > TimeSpan.FromSeconds(8) && Plan?.Kind != MediaKind.Image)
            {
                if (Plan?.Fallback is not null)
                {
                    Message = "The TV couldn't play it directly. Retrying through your PC.";
                    UseFallback();
                }
                else
                {
                    Message = "The TV couldn't play this. Try a lower max resolution in Settings.";
                    EndSession();
                }
                return;
            }
        }
    }

    public void HandleLaunchArguments()
    {
        if (HandledLaunchArguments || Renderer is null) return;
        HandledLaunchArguments = true;
        var args = Environment.GetCommandLineArgs();
        string? Value(string flag) => Array.IndexOf(args, flag) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        if (Value("--cast") is { } target)
        {
            if (target.StartsWith("http")) CastLink(target);
            else CastFile(Path.GetFullPath(target));
        }
        else if (Value("--send") is { } name)
        {
            RefreshPlaying();
            SendToTV(PlayingApps.Concat(OtherApps).FirstOrDefault(a => a.Name == name));
        }
        else if (args.Contains("--tv-screen")) StartTVScreen();
        else if (args.Contains("--cast-tab")) CastCurrentTab();
        else if (args.Contains("--mirror"))
        {
            RefreshPlaying();
            if (PlayingApps.Count == 0) StartMirror(ScreenMirror.Targets()[0]);
            else SendToTV(null);
        }
    }
}
