using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;

namespace AnyCast;

public partial class App : Application
{
    private static Mutex? instance;
    private EventWaitHandle? showSignal;
    internal static CastController Controller { get; private set; } = null!;
    internal static Updater Updater { get; private set; } = null!;
    internal static IntPtr MainHandle => Current.MainWindow is { } window ? new WindowInteropHelper(window).Handle : IntPtr.Zero;
    private Tray? tray;

    public static void OnMain(Action action)
    {
        var dispatcher = Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    public static void Quit() => OnMain(() => Current.Shutdown());

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        WaitForPreviousVersion(e.Args);
        instance = new Mutex(true, "AnyCast.Instance", out var first);
        showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "AnyCast.Show");
        if (!first)
        {
            showSignal.Set();
            Shutdown();
            return;
        }
        Log.Rotate();
        Log.Write($"AnyCast {Updater.CurrentVersion} started");
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Write($"unhandled: {args.Exception}");
            args.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Write($"unobserved: {args.Exception.InnerException?.Message}");
            args.SetObserved();
        };

        Controller = new CastController();
        Updater = new Updater { CanInstallNow = () => Controller.Plan is null && Controller.Working is null };
        Updater.Start();
        tray = new Tray(Controller, Updater);
        ListenForShow();
        if (!e.Args.Contains("--background")) ShowMain();
    }

    // An update starts the new copy before the old one has quit, so the new one waits for it.
    private static void WaitForPreviousVersion(string[] args)
    {
        var index = Array.IndexOf(args, "--after-update");
        if (index < 0 || index + 1 >= args.Length || !int.TryParse(args[index + 1], out var pid)) return;
        try
        {
            using var previous = Process.GetProcessById(pid);
            previous.WaitForExit(15000);
        }
        catch (ArgumentException) { }
    }

    private void ListenForShow()
    {
        var signal = showSignal!;
        new Thread(() =>
        {
            while (signal.WaitOne()) OnMain(ShowMain);
        }) { IsBackground = true, Name = "show signal" }.Start();
    }

    public static void ShowMain()
    {
        if (Current.MainWindow is not MainWindow window)
        {
            window = new MainWindow { DataContext = Controller };
            Current.MainWindow = window;
            window.Closed += (_, _) => Current.MainWindow = null;
        }
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    public static void ShowSettings()
    {
        Prefs.Shared.Sidebar = "settings";
        ShowMain();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        tray?.Dispose();
        Controller?.Shutdown();
        base.OnExit(e);
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        Controller?.Shutdown();
        base.OnSessionEnding(e);
    }
}
