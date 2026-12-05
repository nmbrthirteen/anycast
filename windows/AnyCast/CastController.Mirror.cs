using System.Drawing;
using System.Windows.Media;

namespace AnyCast;

partial class CastController
{
    public void LoadMirrorTargets()
    {
        MirrorTargets = ScreenMirror.Targets();
        _ = LoadThumbnails(MirrorTargets);
    }

    private async Task LoadThumbnails(List<MirrorTarget> targets)
    {
        var found = new Dictionary<MirrorTarget, ImageSource>();
        foreach (var target in targets)
        {
            if (await Task.Run(() => ScreenMirror.Thumbnail(target)) is { } image) found[target] = image;
            if (found.Count % 4 == 0 || target == targets[^1]) Thumbnails = new(found);
        }
    }

    public void StartMirror(MirrorTarget target) => Run("Starting mirroring", cancel => MirrorCast(target, cancel));

    public void RefreshPlaying()
    {
        var (playing, others) = Media.Scan();
        playing = [.. playing.OrderBy(a => Foreground.Rank(a.Pid))];
        others = [.. others.OrderBy(a => Foreground.Rank(a.Pid))];
        if (!playing.SequenceEqual(PlayingApps))
        {
            Log.Write($"playing apps: {string.Join(", ", playing.Select(a => a.Name))}");
            PlayingApps = playing;
        }
        if (!others.SequenceEqual(OtherApps)) OtherApps = others;
    }

    public void SendToTV(PlayingApp? chosen) => Run("Finding what's playing", async cancel =>
    {
        RefreshPlaying();
        var app = chosen ?? PlayingApps.FirstOrDefault()
            ?? throw new Failure("Nothing has played sound in the last few minutes. Start the video, or pick the app from the menu.");
        await SendToTVScreen(app, cancel);
    });

    public void StartTVScreen() => Run("Turning on the TV screen", ShowTVScreen);

    public void StartMirrorWithPicker() => Run("Choose what to mirror", MirrorWithPicker);

    public async Task MirrorWindow(PlayingApp app, CancellationToken cancel)
    {
        var found = await WindowTarget(app) ?? await ShowDesktop(app);
        if (found is null)
        {
            if (ScreenMirror.HasWindowOnOtherDesktop(app.Pid)) throw new Failure(OtherDesktopMessage(app.Name));
            await MirrorWithPicker(cancel);
            return;
        }
        Log.Write($"mirroring playing app {app.Name} crop={found.Crop?.ToString() ?? "none"}");
        await MirrorCast(found, cancel);
    }

    // Windows draws nothing for a window on another virtual desktop, so that desktop is brought into view first.
    private async Task<MirrorTarget?> ShowDesktop(PlayingApp app)
    {
        if (!ScreenMirror.HasWindowOnOtherDesktop(app.Pid)) return null;
        if (Desktop.Windows().FirstOrDefault(w => w.Pid == app.Pid && w.Cloaked) is { } window) Desktop.Activate(window.Handle);
        for (var i = 0; i < 10; i++)
        {
            await Task.Delay(300);
            if (await WindowTarget(app) is { } target) return target;
        }
        return null;
    }

    private async Task<MirrorTarget?> WindowTarget(PlayingApp app)
    {
        if (ScreenMirror.FrontWindow(app.Pid) is not { } window) return null;
        if (BrowserWatcher.NameFor(app.Exe) is not null && window.Kind is MirrorKind.Window w)
            return window with { Crop = await VideoFullscreen.VideoCrop(w.Handle) };
        return window;
    }

    public async Task MirrorWithPicker(CancellationToken cancel)
    {
        // Windows' picker needs a window to belong to, so the main window opens first when casting from the tray.
        if (App.MainHandle == IntPtr.Zero) App.ShowMain();
        var target = await ScreenMirror.PickWithSystemPicker(App.MainHandle) ?? throw new OperationCanceledException();
        cancel.ThrowIfCancellationRequested();
        Mirror.Start(target, MirrorSettings);
        await CastMirror(target.Title, cancel);
    }

    // Display changes (a laptop lid closing, the TV screen driver restarting) can end capture. Capture restarts
    // on the same TV screen, or on a new one when the old one is gone.
    private void MirrorStopped()
    {
        Log.Write($"capture stopped, tv screen online={TVScreen.IsOnline}");
        if (Plan?.Mode != CastMode.Mirror) return;
        LastDisplayChange = DateTime.UtcNow;
        if (!TvScreenOn)
        {
            Stop();
            return;
        }
        CaptureRestarts = [.. CaptureRestarts.Where(d => DateTime.UtcNow - d < TimeSpan.FromSeconds(60)), DateTime.UtcNow];
        if (CaptureRestarts.Count > 3)
        {
            Message = "Windows kept stopping the capture. Start casting again.";
            Stop();
            return;
        }
        RestartTask?.Cancel();
        var source = RestartTask = new CancellationTokenSource();
        _ = RestartCaptureLater(source.Token);
    }

    private async Task RestartCaptureLater(CancellationToken cancel)
    {
        try
        {
            await Task.Delay(1000, cancel);
            if (Plan?.Mode != CastMode.Mirror) return;
            await RestartCapture(cancel);
        }
        catch (Exception error)
        {
            if (cancel.IsCancellationRequested) return;
            Message = error.Message;
            Stop();
        }
    }

    private async Task RestartCapture(CancellationToken cancel)
    {
        if (!TvScreenOn) return;
        var device = TVScreen.IsOnline ? TVScreen.Device! : await TVScreen.TurnOn(cancel);
        cancel.ThrowIfCancellationRequested();
        var size = (Mirror.Width, Mirror.Height);
        var target = TVScreenTarget(device);
        Mirror.Start(target, Mirror.Settings);
        Log.Write($"capture restarted on {target.Title}");
        if (size != (Mirror.Width, Mirror.Height) && Plan is { } plan) Reconnect(plan);
        ScheduleRestore();
    }

    private void ScreensChanged() => ScheduleRestore();

    // Waits for Windows to finish rearranging screens, then puts the video back on the TV screen if it was knocked off.
    private void ScheduleRestore()
    {
        if (!TvScreenOn) return;
        if (!TVScreen.HasPhysicalDisplay()) PhysicalScreenWasOn = false;
        RestoreTask?.Cancel();
        var previous = RestoreRunning;
        var source = RestoreTask = new CancellationTokenSource();
        RestoreRunning = RestoreLater(previous, source.Token);
    }

    private async Task RestoreLater(Task? previous, CancellationToken cancel)
    {
        if (previous is not null) await previous;
        try { await RestoreNow(cancel); } catch (OperationCanceledException) { }
    }

    private async Task RestoreNow(CancellationToken cancel)
    {
        await Task.Delay(2000, cancel);
        if (!TvScreenOn) return;
        var physicalBack = TVScreen.HasPhysicalDisplay() && !PhysicalScreenWasOn;
        PhysicalScreenWasOn = TVScreen.HasPhysicalDisplay();
        SendStraysHome(anyTime: physicalBack);
        if (Working is not null || SentWindow is not { } sent || TVScreen.Bounds is not { } bounds) return;
        if (!await WindowMover.Restore(sent, bounds)) return;
        if (IsBrowser(sent.Pid)) await VideoFullscreen.Restore(bounds, sent.Hwnd, cancel);
    }

    private void SendStraysHome(bool anyTime = false) => WindowMover.SendHome(TVScreen.StrayWindows(anyTime), SentWindow);

    private static bool IsBrowser(int pid) => Desktop.ExeName(pid) is { } exe && BrowserWatcher.NameFor(exe) is not null;

    public void LeaveTVScreen()
    {
        RestoreTask?.Cancel();
        TVScreen.TurnOff();
        TvScreenOn = false;
        SentWindow = null;
    }

    public void TuneMirrorLatency(double tvPosition)
    {
        if (Mirror.WindowHandle is { } hwnd && !ScreenMirror.IsOnScreen(hwnd) && Message is null && Plan?.Title is { } title)
            Message = OtherDesktopMessage(title.Split(':')[0]);
        var buffered = Mirror.StreamSeconds - tvPosition;
        // The TV reports whole seconds, so a position that holds for several polls means it ran dry and is rebuffering.
        TVPositionRepeats = tvPosition == LastTVPosition ? TVPositionRepeats + 1 : 0;
        LastTVPosition = tvPosition;
        if (TVPositionRepeats >= 3)
        {
            TVPositionRepeats = 0;
            LatencyTarget = Math.Min(LatencyTarget + 0.5, 5);
            Log.Write($"tv stalled, keeping {LatencyTarget}s buffered from now on");
        }
        if (Prefs.Shared.LowLatency)
        {
            if (buffered > LatencyTarget + 0.6) Mirror.Speed = 0.8;
            else if (buffered < LatencyTarget) Mirror.Speed = 1;
        }
        Log.Write($"mirror buffered {buffered:0.0}s speed {Mirror.Speed:0.0} | {Mirror.TakeStats()}");
    }

    private void CastTabStream(TabSession session)
    {
        session.Ended += () => App.OnMain(() =>
        {
            if (Plan?.Mode == CastMode.Tab) Stop();
        });
        Run($"Sending {session.Title} to the TV", cancel =>
            Cast(new CastPlan(session.Title, MediaKind.Video, 0, CastMode.Tab, new Source.Live(session.MakeProducer)), cancel));
    }

    private static MirrorSettings MirrorSettings
    {
        get
        {
            var p = Prefs.Shared;
            return new MirrorSettings(p.MirrorFPS, p.MirrorBitrate, Math.Min(p.MaxHeight == 0 ? 1080 : p.MaxHeight, 1080), p.MirrorCursor, p.MirrorAudio);
        }
    }

    private static MirrorTarget TVScreenTarget(string device) => new(new MirrorKind.Display(device), "TV screen");

    private async Task ShowTVScreen(CancellationToken cancel)
    {
        var device = await TVScreen.TurnOn(cancel);
        TvScreenOn = true;
        if (Plan?.Mode == CastMode.Mirror && Mirror.DisplayDevice == device) return;
        cancel.ThrowIfCancellationRequested();
        Mirror.Start(TVScreenTarget(device), MirrorSettings);
        await CastMirror("TV screen", cancel);
        _ = Task.Delay(2000).ContinueWith(_ => App.OnMain(() => SendStraysHome()));
    }

    // The TV takes several seconds to start playing, so it loads while the window moves over.
    private async Task SendToTVScreen(PlayingApp app, CancellationToken cancel)
    {
        await TVScreen.TurnOn(cancel);
        TvScreenOn = true;
        var casting = ShowTVScreen(cancel);
        var moved = false;
        if (WindowMover.FrontWindow(app.Pid) is { } hwnd && TVScreen.Bounds is { } bounds)
        {
            SentWindow = new SentWindow(app.Pid, hwnd, false);
            moved = await WindowMover.Move(hwnd, bounds);
            SentWindow = moved ? new SentWindow(app.Pid, hwnd, Native.IsZoomed(hwnd)) : null;
            if (moved)
            {
                cancel.ThrowIfCancellationRequested();
                Log.Write($"moved {app.Name} onto the tv screen");
                if (IsBrowser(app.Pid)) await VideoFullscreen.Restore(bounds, hwnd, cancel);
            }
        }
        await casting;
        if (!moved) throw new Failure($"Couldn't move {app.Name}'s window. Drag it onto the TV screen, off the right edge of your display.");
    }

    private async Task MirrorCast(MirrorTarget target, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        Mirror.Start(target, MirrorSettings);
        await CastMirror(target.Title, cancel);
    }

    private async Task CastMirror(string title, CancellationToken cancel)
    {
        if (Prefs.Shared.MuteMac && Prefs.Shared.MirrorAudio) PCAudio.Mute();
        var mirror = Mirror;
        await Cast(new CastPlan(title, MediaKind.Video, 0, CastMode.Mirror, new Source.Live(mirror.MakeProducer)), cancel);
    }

    private static string OtherDesktopMessage(string app) =>
        $"{app}'s video is on another desktop, and Windows doesn't draw windows there, so the TV would show black. Keep it on the desktop you're using, or pop the video out with picture in picture.";
}
