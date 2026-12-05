using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace AnyCast;

sealed record PlayingApp(string Name, string Exe, int Pid);

// Remembers which apps were in front most recently, from Windows' foreground change events.
sealed class ForegroundWatcher
{
    private readonly List<int> order = [];
    private readonly Native.WinEventDelegate callback;
    public event Action<int>? Activated;

    public ForegroundWatcher()
    {
        callback = (_, _, hwnd, _, _, _, _) =>
        {
            var pid = Native.ProcessId(hwnd);
            if (pid == 0) return;
            order.Remove(pid);
            order.Insert(0, pid);
            Activated?.Invoke(pid);
        };
        Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, callback, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
    }

    public int Rank(int pid)
    {
        var index = order.IndexOf(pid);
        return index < 0 ? int.MaxValue : index;
    }
}

sealed class MediaDetector
{
    private static readonly HashSet<string> VideoPlayers =
    [
        "vlc", "mpc-hc64", "mpc-hc", "mpc-be64", "mpc-be", "mpv", "potplayermini64", "potplayermini", "wmplayer",
        "microsoft.media.player", "plex", "plex htpc", "kodi", "stremio", "netflix",
    ];
    // Paused videos and ad gaps stop the audio stream, so an app counts as playing for a while after its last sound.
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(180);
    private readonly Dictionary<int, DateTime> lastHeard = [];
    private readonly Dictionary<int, string> names = [];
    private HashSet<int> audible = [];
    private string lastSignature = "";
    private DispatcherTimer? timer;
    public event Action? Changed;

    // Windows has no single event for "an app started making sound", so audio sessions and windows are checked every two seconds.
    public void Start()
    {
        if (timer is not null) return;
        timer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => Poll(), Dispatcher.CurrentDispatcher);
        timer.Start();
    }

    public void Stop() => timer?.Stop();

    private void Poll()
    {
        var signature = string.Join(',', AudiblePids().Order()) + "|" + string.Join(',', AppWindows().Select(w => w.Pid).Distinct().Order());
        if (signature == lastSignature) return;
        lastSignature = signature;
        Changed?.Invoke();
    }

    public (List<PlayingApp> Playing, List<PlayingApp> Others) Scan()
    {
        var windows = AppWindows();
        var apps = windows.Select(w => w.Pid).Distinct().ToList();
        var now = DateTime.UtcNow;
        var heard = AudiblePids().Select(pid => Owner(pid, apps)).OfType<int>().ToHashSet();
        // Scans only run on changes, so an app that was audible at the last scan played until now.
        foreach (var pid in heard.Union(audible)) lastHeard[pid] = now;
        audible = heard;
        foreach (var pid in lastHeard.Keys.ToList())
        {
            if (now - lastHeard[pid] >= Grace || !apps.Contains(pid)) lastHeard.Remove(pid);
        }
        foreach (var pid in names.Keys.Where(pid => !apps.Contains(pid)).ToList()) names.Remove(pid);

        var playing = apps.Where(lastHeard.ContainsKey).Select(App).OfType<PlayingApp>().ToList();
        var others = apps.Where(pid => !lastHeard.ContainsKey(pid)).Select(App).OfType<PlayingApp>()
            .Where(app => VideoPlayers.Contains(app.Exe) || BrowserWatcher.NameFor(app.Exe) is not null).ToList();
        return (playing, others);
    }

    private static List<AppWindow> AppWindows()
    {
        var own = Environment.ProcessId;
        return Desktop.Windows().Where(w => w.Pid != own).ToList();
    }

    private PlayingApp? App(int pid)
    {
        if (Desktop.ExeName(pid) is not { } exe) return null;
        if (!names.TryGetValue(pid, out var name)) names[pid] = name = Desktop.AppName(pid);
        return new PlayingApp(name, exe, pid);
    }

    // Browsers play sound from a helper process with the same executable, so sound is attributed to the window that owns that name.
    private static int? Owner(int pid, List<int> apps)
    {
        if (apps.Contains(pid)) return pid;
        var exe = Desktop.ExeName(pid);
        return exe is null ? null : apps.FirstOrDefault(app => Desktop.ExeName(app) == exe) is var match && match != 0 ? match : null;
    }

    private static HashSet<int> AudiblePids()
    {
        var pids = new HashSet<int>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (var i = 0; i < sessions.Count; i++)
                    {
                        var session = sessions[i];
                        if (session.State == AudioSessionState.AudioSessionStateActive && !session.IsSystemSoundsSession)
                            pids.Add((int)session.GetProcessID);
                    }
                }
            }
        }
        catch (Exception error) { Log.Write($"media detector: {error.Message}"); }
        pids.Remove(0);
        return pids;
    }
}
