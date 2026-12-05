using System.Drawing;

namespace AnyCast;

sealed record SentWindow(int Pid, IntPtr Hwnd, bool Maximized);

static class WindowMover
{
    public static IntPtr? FrontWindow(int pid)
    {
        var windows = Desktop.Windows().Where(w => w.Pid == pid).ToList();
        var window = windows.FirstOrDefault(w => !w.Cloaked && !w.Minimized) ?? windows.FirstOrDefault();
        if (window is null) Log.Write($"move: no window found for pid {pid}");
        return window?.Handle;
    }

    // A maximized or minimized window ignores a new position, so it's restored first, moved, then maximized on the TV screen.
    public static async Task<bool> Move(IntPtr hwnd, Rectangle bounds)
    {
        Desktop.Activate(hwnd);
        if (Native.IsZoomed(hwnd) || Native.IsIconic(hwnd))
        {
            Native.ShowWindow(hwnd, Native.SW_RESTORE);
            await Task.Delay(400);
        }
        var landed = false;
        for (var attempt = 1; attempt <= 4 && !landed; attempt++)
        {
            Native.SetWindowPos(hwnd, IntPtr.Zero, bounds.X + 40, bounds.Y + 40, bounds.Width - 80, bounds.Height - 80,
                Native.SWP_NOZORDER | Native.SWP_SHOWWINDOW);
            await Task.Delay(300);
            landed = IsInside(hwnd, bounds);
            Log.Write($"move: attempt {attempt} landed={landed} at {Native.Frame(hwnd)}");
        }
        if (!landed) return false;
        Native.ShowWindow(hwnd, Native.SW_MAXIMIZE);
        await Task.Delay(500);
        Desktop.Activate(hwnd);
        var stayed = IsInside(hwnd, bounds);
        Log.Write($"move: maximized on tv={stayed}");
        return stayed;
    }

    private static bool IsInside(IntPtr hwnd, Rectangle bounds)
    {
        var frame = Native.Frame(hwnd);
        var center = new Point(frame.X + frame.Width / 2, frame.Y + frame.Height / 2);
        return Rectangle.Inflate(bounds, 8, 8).Contains(center);
    }

    // Display changes (a laptop lid closing, the driver restarting) can push the video off the TV screen or bury it.
    // A window still in place and in front is left alone so focus on the laptop isn't taken.
    // Returns true when the window had to be moved, which also ends a web page's own full screen.
    public static async Task<bool> Restore(SentWindow sent, Rectangle bounds)
    {
        if (!Native.IsWindow(sent.Hwnd)) return false;
        var inPlace = IsInside(sent.Hwnd, bounds) && Native.IsZoomed(sent.Hwnd) == sent.Maximized && !Native.IsIconic(sent.Hwnd);
        if (inPlace && FrontmostOwner(bounds) == sent.Pid) return false;
        if (inPlace)
        {
            Desktop.Activate(sent.Hwnd);
            await Task.Delay(1000);
            if (FrontmostOwner(bounds) == sent.Pid)
            {
                Log.Write($"raised pid {sent.Pid} on the tv screen");
                return false;
            }
        }
        var moved = await Move(sent.Hwnd, bounds);
        Log.Write($"moved pid {sent.Pid} back onto the tv screen: {moved}");
        return moved;
    }

    public static void SendHome(IEnumerable<(IntPtr Hwnd, int Pid, Rectangle Frame, Rectangle Home)> strays, SentWindow? sent)
    {
        foreach (var stray in strays)
        {
            if (stray.Pid == sent?.Pid || stray.Hwnd == sent?.Hwnd || stray.Pid == Environment.ProcessId) continue;
            if (Native.IsZoomed(stray.Hwnd)) Native.ShowWindow(stray.Hwnd, Native.SW_RESTORE);
            Native.SetWindowPos(stray.Hwnd, IntPtr.Zero, stray.Home.X, stray.Home.Y, stray.Home.Width, stray.Home.Height,
                Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            Log.Write($"put pid {stray.Pid}'s window back where it was, off the tv screen");
        }
    }

    private static int? FrontmostOwner(Rectangle bounds)
    {
        var center = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        return Desktop.Windows().FirstOrDefault(w => !w.Cloaked && !w.Minimized && w.Frame.Contains(center))?.Pid;
    }
}
