using System.Diagnostics;
using System.Drawing;

namespace AnyCast;

sealed record AppWindow(IntPtr Handle, int Pid, string Title, Rectangle Frame, bool Cloaked, bool Minimized);

sealed record DisplayInfo(IntPtr Handle, string Device, Rectangle Bounds, bool Primary);

static class Desktop
{
    private static readonly HashSet<string> ShellClasses = ["Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow"];

    // Top-level windows a person would call an app window, front to back.
    public static List<AppWindow> Windows()
    {
        var result = new List<AppWindow>();
        Native.EnumWindows((hwnd, _) =>
        {
            if (!Native.IsWindowVisible(hwnd) || Native.GetWindow(hwnd, Native.GW_OWNER) != IntPtr.Zero) return true;
            var exStyle = (long)Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE);
            if ((exStyle & Native.WS_EX_TOOLWINDOW) != 0) return true;
            if (ShellClasses.Contains(Native.ClassName(hwnd))) return true;
            var title = Native.WindowTitle(hwnd);
            if (title.Length == 0) return true;
            var minimized = Native.IsIconic(hwnd);
            var frame = Native.Frame(hwnd);
            if (!minimized && (frame.Width < 50 || frame.Height < 50)) return true;
            result.Add(new AppWindow(hwnd, Native.ProcessId(hwnd), title, frame, Native.IsCloaked(hwnd), minimized));
            return true;
        }, IntPtr.Zero);
        return result;
    }

    public static List<DisplayInfo> Displays()
    {
        var result = new List<DisplayInfo>();
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr _, ref Native.RECT _, IntPtr _) =>
        {
            var info = new Native.MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFOEX>() };
            if (Native.GetMonitorInfo(monitor, ref info))
                result.Add(new DisplayInfo(monitor, info.szDevice, info.rcMonitor.ToRectangle(), (info.dwFlags & 1) != 0));
            return true;
        }, IntPtr.Zero);
        return [.. result.OrderByDescending(d => d.Primary).ThenBy(d => d.Bounds.X)];
    }

    public static DisplayInfo? Display(string device) => Displays().FirstOrDefault(d => d.Device.Equals(device, StringComparison.OrdinalIgnoreCase));

    public static int ForegroundPid() => Native.ProcessId(Native.GetForegroundWindow());

    // Windows only lets the app that received the last input take the foreground. A synthetic Alt press counts as input.
    public static void Activate(IntPtr hwnd)
    {
        if (Native.IsIconic(hwnd)) Native.ShowWindow(hwnd, Native.SW_RESTORE);
        Native.Keys((Native.VK_MENU, false), (Native.VK_MENU, true));
        Native.SetForegroundWindow(hwnd);
        Native.BringWindowToTop(hwnd);
    }

    public static string AppName(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var path = process.MainModule?.FileName;
            var description = path is null ? null : FileVersionInfo.GetVersionInfo(path).FileDescription;
            return string.IsNullOrWhiteSpace(description) ? process.ProcessName : description.Trim();
        }
        catch (Exception) { return ExeName(pid) ?? "App"; }
    }

    public static string? ExeName(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName.ToLowerInvariant();
        }
        catch (Exception) { return null; }
    }

    public static string? ExePath(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.MainModule?.FileName;
        }
        catch (Exception) { return null; }
    }
}
