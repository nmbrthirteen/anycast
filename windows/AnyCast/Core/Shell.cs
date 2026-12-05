using System.Diagnostics;
using System.Reflection;
using Microsoft.Win32;

namespace AnyCast;

static class Shell
{
    public static void Reveal(string path)
    {
        try { Process.Start("explorer.exe", $"/select,\"{path}\""); } catch (Exception) { }
    }

    public static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch (Exception) { }
    }

    // Windows' Cast panel streams the screen with Miracast, which has far less delay than DLNA, on TVs that support screen mirroring.
    public static void OpenCastPanel() =>
        Native.Keys((Native.VK_LWIN, false), (Native.VK_K, false), (Native.VK_K, true), (Native.VK_LWIN, true));
}

static class Firewall
{
    private const string RuleName = "AnyCast";

    // The TV connects to AnyCast to fetch the stream, and SSDP answers arrive as unsolicited UDP, so both need an inbound rule.
    public static bool IsAllowed()
    {
        try
        {
            var info = Tools.StartInfo("netsh.exe", ["advfirewall", "firewall", "show", "rule", $"name={RuleName}"]);
            using var process = Process.Start(info)!;
            process.StandardOutput.ReadToEnd();
            process.WaitForExit(5000);
            return process.ExitCode == 0;
        }
        catch (Exception) { return false; }
    }

    public static async Task<bool> Allow()
    {
        var exe = Environment.ProcessPath ?? "";
        var info = new ProcessStartInfo("netsh.exe",
            $"advfirewall firewall add rule name={RuleName} dir=in action=allow program=\"{exe}\" enable=yes profile=any")
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            using var process = Process.Start(info);
            if (process is null) return false;
            await process.WaitForExitAsync();
            Log.Write($"firewall rule added: {process.ExitCode == 0}");
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}

static class LaunchAtLogin
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue("AnyCast") is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue("AnyCast", $"\"{Environment.ProcessPath}\" --background");
            else key.DeleteValue("AnyCast", throwOnMissingValue: false);
        }
    }
}

static class Extension
{
    public static readonly string Folder = Path.Combine(Paths.Data, "Extension");

    // Chrome loads unpacked extensions from a fixed folder, so the bundled copy is written there on every launch.
    public static void Install()
    {
        try
        {
            if (Directory.Exists(Folder)) Directory.Delete(Folder, recursive: true);
            var assembly = Assembly.GetExecutingAssembly();
            foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("Extension/")))
            {
                var target = Path.Combine(Folder, name["Extension/".Length..].Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var source = assembly.GetManifestResourceStream(name)!;
                using var file = File.Create(target);
                source.CopyTo(file);
            }
        }
        catch (Exception error) { Log.Write($"extension install failed: {error.Message}"); }
    }

    public static void RevealFolder() => Shell.Open(Folder);
}
