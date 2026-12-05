using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AnyCast;

// Keeping the PC awake needs no permission on Windows. Casting with the lid closed sets the current power plan's
// "closing the lid" action to "Do nothing" while casting, and puts back whatever it was.
sealed class Power
{
    private static Guid buttons = new("4f971e89-eebd-4455-a8de-9e59040e7347");
    private static Guid lidAction = new("5ca83367-6e45-459f-a27b-476b1d01c936");
    private const string SavedKey = "lidActionByAnyCast";
    private bool awake;
    private bool lidChanged;

    // A crash or force quit skips AllowSleep, so the next launch puts the lid action back.
    public Power()
    {
        if (Store.Get(SavedKey, "") is { Length: > 0 } saved) RestoreLid(saved);
    }

    public void KeepAwake(bool lidClosed)
    {
        if (!awake)
        {
            Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED | Native.ES_AWAYMODE_REQUIRED);
            awake = true;
        }
        if (!lidClosed || lidChanged) return;
        if (ReadLid() is not { } current) throw new Failure("AnyCast couldn't read your power plan. Keep the lid open while casting.");
        if (current is (0, 0)) return;
        if (!WriteLid(0, 0)) throw new Failure("Windows didn't let AnyCast change what closing the lid does. Keep the lid open while casting.");
        lidChanged = true;
        var saved = $"{current.Ac},{current.Dc}";
        Store.Set(SavedKey, saved);
        RestoreWhenAppExits(current);
    }

    public void AllowSleep()
    {
        if (awake)
        {
            Native.SetThreadExecutionState(Native.ES_CONTINUOUS);
            awake = false;
        }
        if (!lidChanged) return;
        RestoreLid(Store.Get(SavedKey, ""));
        lidChanged = false;
    }

    private static void RestoreLid(string saved)
    {
        var parts = saved.Split(',');
        if (parts.Length == 2 && uint.TryParse(parts[0], out var ac) && uint.TryParse(parts[1], out var dc) && WriteLid(ac, dc))
        {
            Store.Set<string?>(SavedKey, null);
            Log.Write($"lid action restored to {ac},{dc}");
        }
    }

    private static (uint Ac, uint Dc)? ReadLid()
    {
        if (Native.PowerGetActiveScheme(IntPtr.Zero, out var pointer) != 0) return null;
        try
        {
            var scheme = Marshal.PtrToStructure<Guid>(pointer);
            if (Native.PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref buttons, ref lidAction, out var ac) != 0) return null;
            if (Native.PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref buttons, ref lidAction, out var dc) != 0) return null;
            return (ac, dc);
        }
        finally { Native.LocalFree(pointer); }
    }

    private static bool WriteLid(uint ac, uint dc)
    {
        if (Native.PowerGetActiveScheme(IntPtr.Zero, out var pointer) != 0) return false;
        try
        {
            var scheme = Marshal.PtrToStructure<Guid>(pointer);
            return Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref buttons, ref lidAction, ac) == 0
                && Native.PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref buttons, ref lidAction, dc) == 0
                && Native.PowerSetActiveScheme(IntPtr.Zero, ref scheme) == 0;
        }
        finally { Native.LocalFree(pointer); }
    }

    // The values go in as numbers only, never text from elsewhere, so the script can't be steered.
    private static bool watching;

    private static void RestoreWhenAppExits((uint Ac, uint Dc) lid)
    {
        if (watching) return;
        watching = true;
        var script = $"Wait-Process -Id {Environment.ProcessId}; " +
            $"powercfg /setacvalueindex SCHEME_CURRENT SUB_BUTTONS LIDACTION {lid.Ac}; " +
            $"powercfg /setdcvalueindex SCHEME_CURRENT SUB_BUTTONS LIDACTION {lid.Dc}; powercfg /setactive SCHEME_CURRENT";
        try
        {
            Process.Start(new ProcessStartInfo("powershell.exe", ["-NoProfile", "-WindowStyle", "Hidden", "-Command", script])
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch (Exception error) { Log.Write($"couldn't start lid restore watcher: {error.Message}"); }
    }
}
