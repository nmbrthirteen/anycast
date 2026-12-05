using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AnyCast;

// Windows has no public API for a virtual display, so the TV screen comes from Parsec's signed virtual display driver,
// installed once with an admin prompt. Its displays are added and removed on demand, like the Mac's private SkyLight display.
static class ParsecVdd
{
    private const string InstallerUrl = "https://builds.parsec.app/vdd/parsec-vdd-0.45.0.0.exe";
    private const string InstallerSha256 = "e23332448fdaf5aa017cb308db5ef6855fac526a7ded05d80c039404126d5362";
    private static readonly Guid AdapterInterface = new("00b41627-04c4-429e-a26e-0265cf50c8fa");
    public const string MonitorId = "PSCCDD0";

    public const uint IoctlAdd = 0x0022e004, IoctlRemove = 0x0022a008, IoctlUpdate = 0x0022a00c;

    public static bool IsInstalled
    {
        get
        {
            using var handle = Open();
            return handle is not null;
        }
    }

    public static async Task Install()
    {
        var installer = await ToolInstaller.Download(InstallerUrl, null);
        try
        {
            if (ToolInstaller.Sha256(installer) != InstallerSha256) throw new Failure("The TV screen driver download was damaged. Try again.");
            var exe = installer + ".exe";
            File.Move(installer, exe);
            installer = exe;
            Process process;
            try
            {
                process = Process.Start(new ProcessStartInfo(exe, "/S") { UseShellExecute = true, Verb = "runas" })
                    ?? throw new Failure("The TV screen driver installer didn't start.");
            }
            catch (System.ComponentModel.Win32Exception)
            {
                throw new Failure("The TV screen needs a one-time driver install, which asks for admin permission. Try again and click Yes.");
            }
            await process.WaitForExitAsync();
            for (var attempt = 0; attempt < 20 && !IsInstalled; attempt++) await Task.Delay(500);
            if (!IsInstalled) throw new Failure("The TV screen driver didn't finish installing. Restart your PC and try again.");
            Log.Write("installed the parsec virtual display driver");
        }
        finally
        {
            try { File.Delete(installer); } catch (IOException) { }
        }
    }

    public static SafeFileHandle? Open()
    {
        var guid = AdapterInterface;
        var set = Native.SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero, Native.DIGCF_PRESENT | Native.DIGCF_DEVICEINTERFACE);
        if (set == new IntPtr(-1)) return null;
        try
        {
            var data = new Native.SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<Native.SP_DEVICE_INTERFACE_DATA>() };
            for (uint index = 0; Native.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, index, ref data); index++)
            {
                Native.SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out var required, IntPtr.Zero);
                var detail = Marshal.AllocHGlobal((int)required);
                try
                {
                    // SP_DEVICE_INTERFACE_DETAIL_DATA_W reports a size of 8 on 64-bit Windows; the path starts after its 4-byte size field.
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                    if (!Native.SetupDiGetDeviceInterfaceDetail(set, ref data, detail, required, out _, IntPtr.Zero)) continue;
                    var path = Marshal.PtrToStringUni(detail + 4);
                    if (path is null) continue;
                    var handle = Native.CreateFile(path, Native.GENERIC_READ | Native.GENERIC_WRITE, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE,
                        IntPtr.Zero, Native.OPEN_EXISTING,
                        Native.FILE_ATTRIBUTE_NORMAL | Native.FILE_FLAG_NO_BUFFERING | Native.FILE_FLAG_OVERLAPPED | Native.FILE_FLAG_WRITE_THROUGH, IntPtr.Zero);
                    if (!handle.IsInvalid) return handle;
                    handle.Dispose();
                }
                finally { Marshal.FreeHGlobal(detail); }
            }
            return null;
        }
        finally { Native.SetupDiDestroyDeviceInfoList(set); }
    }

    // The driver takes a fixed 32-byte input and answers with one integer, asynchronously.
    public static unsafe int Control(SafeFileHandle device, uint code, ReadOnlySpan<byte> data = default)
    {
        var input = (byte*)NativeMemory.AllocZeroed(32);
        var output = (byte*)NativeMemory.AllocZeroed(4);
        var overlapped = (NativeOverlapped*)NativeMemory.AllocZeroed((nuint)sizeof(NativeOverlapped));
        using var done = new ManualResetEvent(false);
        try
        {
            data[..Math.Min(data.Length, 32)].CopyTo(new Span<byte>(input, 32));
            overlapped->EventHandle = done.SafeWaitHandle.DangerousGetHandle();
            Native.DeviceIoControl(device, code, input, 32, output, 4, out _, overlapped);
            if (!Native.GetOverlappedResultEx(device, overlapped, out _, 5000, false)) return -1;
            return *(int*)output;
        }
        finally
        {
            NativeMemory.Free(input);
            NativeMemory.Free(output);
            NativeMemory.Free(overlapped);
        }
    }
}

sealed class TVScreen
{
    private SafeFileHandle? driver;
    private int index = -1;
    private volatile bool keepingAlive;
    private Dictionary<IntPtr, (int Pid, Rectangle Frame)> homeFrames = [];
    private DateTime turnedOnAt = DateTime.MinValue;
    public string? Device { get; private set; }

    public Rectangle? Bounds => Device is null ? null : Desktop.Display(Device)?.Bounds;
    public bool IsOnline => Bounds is not null;

    public async Task<string> TurnOn(CancellationToken cancel)
    {
        if (Device is { } existing && IsOnline) return existing;
        TurnOff();
        if (!ParsecVdd.IsInstalled) await ParsecVdd.Install();
        homeFrames = VisibleWindows();
        turnedOnAt = DateTime.UtcNow;
        var before = VirtualDisplays();
        driver = ParsecVdd.Open() ?? throw new Failure("Windows didn't load the TV screen driver. Restart your PC and try again.");
        index = await Task.Run(() => ParsecVdd.Control(driver, ParsecVdd.IoctlAdd));
        StartKeepAlive();
        if (index < 0)
        {
            TurnOff();
            throw new Failure("Windows didn't switch on the TV screen. Try again, or restart your PC if it keeps happening.");
        }
        for (var attempt = 0; attempt < 120 && Device is null; attempt++)
        {
            Device = VirtualDisplays().Except(before).FirstOrDefault();
            if (Device is null)
            {
                try { await Task.Delay(100, cancel); }
                catch (OperationCanceledException) { TurnOff(); throw; }
            }
        }
        if (Device is null)
        {
            TurnOff();
            throw new Failure("Windows didn't switch on the TV screen. Try again, or restart your PC if it keeps happening.");
        }
        Log.Write($"tv screen on as {Device}");
        KeepExtended();
        Place(Device);
        // A new screen first appears in a default spot and Windows then moves it, so windows sent too early miss it.
        var placed = Bounds;
        for (var i = 0; i < 10; i++)
        {
            await Task.Delay(200, CancellationToken.None);
            var now = Bounds;
            if (now == placed) break;
            placed = now;
        }
        return Device;
    }

    // The driver removes its displays when it stops hearing from the app, so a crash never leaves a stray screen behind.
    private void StartKeepAlive()
    {
        keepingAlive = true;
        var handle = driver;
        new Thread(() =>
        {
            while (keepingAlive && handle is { IsClosed: false })
            {
                ParsecVdd.Control(handle, ParsecVdd.IoctlUpdate);
                Thread.Sleep(100);
            }
        }) { IsBackground = true, Name = "tv screen keepalive" }.Start();
    }

    public void TurnOff()
    {
        keepingAlive = false;
        if (driver is not null && index >= 0)
        {
            var swapped = (ushort)(((index & 0xFF) << 8) | ((index >> 8) & 0xFF));
            ParsecVdd.Control(driver, ParsecVdd.IoctlRemove, BitConverter.GetBytes(swapped));
            ParsecVdd.Control(driver, ParsecVdd.IoctlUpdate);
        }
        driver?.Dispose();
        driver = null;
        index = -1;
        Device = null;
    }

    public static List<string> VirtualDisplays()
    {
        var result = new List<string>();
        var adapter = new Native.DISPLAY_DEVICE { cb = Marshal.SizeOf<Native.DISPLAY_DEVICE>() };
        for (uint i = 0; Native.EnumDisplayDevices(null, i, ref adapter, 0); i++)
        {
            if ((adapter.StateFlags & Native.DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) != 0)
            {
                var monitor = new Native.DISPLAY_DEVICE { cb = Marshal.SizeOf<Native.DISPLAY_DEVICE>() };
                if ((Native.EnumDisplayDevices(adapter.DeviceName, 0, ref monitor, 0) && monitor.DeviceID.Contains(ParsecVdd.MonitorId))
                    || adapter.DeviceString.Contains("Parsec", StringComparison.OrdinalIgnoreCase))
                    result.Add(adapter.DeviceName);
            }
            adapter.cb = Marshal.SizeOf<Native.DISPLAY_DEVICE>();
        }
        return result;
    }

    public static bool HasPhysicalDisplay()
    {
        var virtuals = VirtualDisplays();
        return Desktop.Displays().Any(d => !virtuals.Contains(d.Device, StringComparer.OrdinalIgnoreCase));
    }

    // If Windows duplicates the screens instead of extending them, the TV would show the PC's desktop. Undo that.
    private static void KeepExtended()
    {
        if (Native.GetDisplayConfigBufferSizes(Native.QDC_DATABASE_CURRENT, out var paths, out var modes) != 0) return;
        var pathBuffer = Marshal.AllocHGlobal((int)paths * 72);
        var modeBuffer = Marshal.AllocHGlobal((int)modes * 64);
        try
        {
            if (Native.QueryDisplayConfig(Native.QDC_DATABASE_CURRENT, ref paths, pathBuffer, ref modes, modeBuffer, out var topology) != 0) return;
            if (topology != Native.DISPLAYCONFIG_TOPOLOGY_CLONE) return;
            Native.SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, Native.SDC_TOPOLOGY_EXTEND | Native.SDC_APPLY);
            Log.Write("tv screen was duplicated, switched back to extended");
        }
        finally
        {
            Marshal.FreeHGlobal(pathBuffer);
            Marshal.FreeHGlobal(modeBuffer);
        }
    }

    // 1080p at 60 Hz, to the right of every other screen, the way the Mac places it.
    private static void Place(string device)
    {
        var others = Desktop.Displays().Where(d => !d.Device.Equals(device, StringComparison.OrdinalIgnoreCase)).ToList();
        var right = others.Count == 0 ? 0 : others.Max(d => d.Bounds.Right);
        var top = others.FirstOrDefault(d => d.Primary)?.Bounds.Top ?? 0;
        var mode = new Native.DEVMODE { dmSize = (short)Marshal.SizeOf<Native.DEVMODE>() };
        if (!Native.EnumDisplaySettings(device, Native.ENUM_CURRENT_SETTINGS, ref mode)) return;
        mode.dmPelsWidth = 1920;
        mode.dmPelsHeight = 1080;
        mode.dmDisplayFrequency = 60;
        mode.dmPositionX = right;
        mode.dmPositionY = top;
        mode.dmFields = Native.DM_PELSWIDTH | Native.DM_PELSHEIGHT | Native.DM_DISPLAYFREQUENCY | Native.DM_POSITION;
        var result = Native.ChangeDisplaySettingsEx(device, ref mode, IntPtr.Zero, Native.CDS_UPDATEREGISTRY | Native.CDS_NORESET, IntPtr.Zero);
        Native.ChangeDisplaySettingsEx(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
        if (result != 0) Log.Write($"tv screen mode change returned {result}");
    }

    // Adding a screen can shuffle other windows onto it. Where every window was just before the TV screen came on is kept
    // for a short while, so windows that land on it by accident can be put back.
    // `anyTime` is for a laptop lid opening: with the lid closed every window had to move onto the TV screen.
    public List<(IntPtr Hwnd, int Pid, Rectangle Frame, Rectangle Home)> StrayWindows(bool anyTime = false)
    {
        if (Bounds is not { } bounds || !(anyTime || DateTime.UtcNow - turnedOnAt < TimeSpan.FromSeconds(20))) return [];
        bool OnTV(Rectangle frame) => bounds.Contains(frame.X + frame.Width / 2, frame.Y + frame.Height / 2);
        return VisibleWindows()
            .Where(w => OnTV(w.Value.Frame) && homeFrames.TryGetValue(w.Key, out var home) && !OnTV(home.Frame))
            .Select(w => (w.Key, w.Value.Pid, w.Value.Frame, homeFrames[w.Key].Frame))
            .ToList();
    }

    private static Dictionary<IntPtr, (int Pid, Rectangle Frame)> VisibleWindows() =>
        Desktop.Windows().Where(w => !w.Cloaked && !w.Minimized).ToDictionary(w => w.Handle, w => (w.Pid, w.Frame));
}
