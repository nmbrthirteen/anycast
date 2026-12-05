using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AnyCast;

abstract record UpdateState
{
    public sealed record Idle : UpdateState;
    public sealed record Checking : UpdateState;
    public sealed record UpToDate : UpdateState;
    public sealed record Downloading(string Version) : UpdateState;
    public sealed record Ready(string Version) : UpdateState;
    public sealed record Failed(string Message) : UpdateState;
}

sealed partial class Updater : ObservableObject
{
    public const string Repo = "nmbrthirteen/anycast";
    private const string Asset = "AnyCast-Windows.zip";
    // Releases are signed with a key only the maintainer holds, so a compromised download host can't push an update.
    private const string PublicKey = """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE0DQIQyrB56oQnjUpcqN4NL0qO9ma
        gQqZ2Ri4hvqY6GYBjlyuDiAkksArf5UBqGyLhHwfi1MtGTBemeg0DYeLRQ==
        -----END PUBLIC KEY-----
        """;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status), nameof(IsReady), nameof(IsChecking))]
    private UpdateState state = new UpdateState.Idle();

    public Func<bool> CanInstallNow { get; set; } = () => true;
    private string? staged;
    private bool waitingToInstall;
    private DispatcherTimer? timer;

    public static string CurrentVersion =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0";

    public string Status => State switch
    {
        UpdateState.Checking => "Checking",
        UpdateState.UpToDate => "You have the latest version",
        UpdateState.Downloading d => $"Downloading {d.Version}",
        UpdateState.Ready r => $"Version {r.Version} is ready",
        UpdateState.Failed f => f.Message,
        _ => "Checks at launch and every 6 hours",
    };

    public bool IsReady => State is UpdateState.Ready;
    public bool IsChecking => State is UpdateState.Checking;

    public void Start()
    {
        CleanUpPrevious();
        _ = Check(Prefs.Shared.AutoUpdate);
        timer = new DispatcherTimer(TimeSpan.FromHours(6), DispatcherPriority.Background, async (_, _) =>
        {
            await ToolInstaller.UpdateYtdlpIfDue();
            if (Prefs.Shared.AutoUpdate) await Check(installAutomatically: true);
        }, Dispatcher.CurrentDispatcher);
        timer.Start();
    }

    public async Task Check(bool installAutomatically)
    {
        State = new UpdateState.Checking();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repo}/releases/latest");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await ToolInstaller.Http.SendAsync(request);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) throw new Failure("No releases found on GitHub");
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var tag = document.RootElement.Str("tag_name") ?? "";
            var version = tag.TrimStart('v');
            if (!IsNewer(version, CurrentVersion))
            {
                State = new UpdateState.UpToDate();
                return;
            }
            var assets = document.RootElement.GetProperty("assets").EnumerateArray()
                .ToDictionary(a => a.Str("name") ?? "", a => a.Str("browser_download_url") ?? "");
            if (!assets.TryGetValue(Asset, out var zipUrl) || !assets.TryGetValue(Asset + ".sig", out var signatureUrl))
                throw new Failure("The latest release has no Windows version yet");

            State = new UpdateState.Downloading(version);
            var zip = await ToolInstaller.Download(zipUrl, null);
            var signature = await ToolInstaller.Http.GetByteArrayAsync(signatureUrl);
            if (!Verify(zip, signature))
            {
                File.Delete(zip);
                throw new Failure("The update isn't signed by the AnyCast developer, so it was skipped");
            }
            var folder = Path.Combine(Path.GetTempPath(), $"anycast-update-{version}");
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            ZipFile.ExtractToDirectory(zip, folder);
            File.Delete(zip);
            staged = Path.Combine(folder, "AnyCast.exe");
            if (!File.Exists(staged)) throw new Failure("The update is missing AnyCast.exe");

            State = new UpdateState.Ready(version);
            Log.Write($"update {version} downloaded and verified");
            if (installAutomatically) InstallWhenIdle();
        }
        catch (Exception error)
        {
            State = new UpdateState.Failed(error.Message);
            Log.Write($"update check failed: {error.Message}");
        }
    }

    private static bool Verify(string file, byte[] signature)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(PublicKey);
        using var stream = File.OpenRead(file);
        return key.VerifyData(stream, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    }

    public void InstallWhenIdle()
    {
        if (staged is null || waitingToInstall) return;
        if (CanInstallNow())
        {
            Install();
            return;
        }
        waitingToInstall = true;
        var retry = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        retry.Tick += (_, _) =>
        {
            retry.Stop();
            waitingToInstall = false;
            InstallWhenIdle();
        };
        retry.Start();
    }

    // Windows can't overwrite a running exe but can rename it, so the old one steps aside and the new one takes its name.
    public void Install()
    {
        if (staged is null || Environment.ProcessPath is not { } target) return;
        var old = target + ".old";
        try
        {
            File.Delete(old);
            File.Move(target, old);
            try { File.Copy(staged, target); }
            catch (Exception)
            {
                File.Move(old, target);
                throw;
            }
        }
        catch (Exception error)
        {
            State = new UpdateState.Failed($"Couldn't install the update: {error.Message}");
            Log.Write($"update install failed: {error.Message}");
            return;
        }
        Log.Write($"installed update over {target}");
        Process.Start(new ProcessStartInfo(target, ["--after-update", Environment.ProcessId.ToString()]) { UseShellExecute = false });
        App.Quit();
    }

    private static void CleanUpPrevious()
    {
        if (Environment.ProcessPath is not { } path) return;
        try { File.Delete(path + ".old"); } catch (Exception) { }
    }

    public static bool IsNewer(string candidate, string current)
    {
        var a = candidate.Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
        var b = current.Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var x = i < a.Length ? a[i] : 0;
            var y = i < b.Length ? b[i] : 0;
            if (x != y) return x > y;
        }
        return false;
    }
}
