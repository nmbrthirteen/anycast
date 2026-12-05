using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AnyCast;

abstract record ToolState
{
    public sealed record Ready : ToolState;
    public sealed record Downloading(string Step, long Done, long Total) : ToolState;
    public sealed record Failed(string Reason) : ToolState;
}

sealed partial class ToolStatus : ObservableObject
{
    public static readonly ToolStatus Shared = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary))]
    private ToolState state = ToolInstaller.IsComplete ? new ToolState.Ready() : new ToolState.Downloading("Getting ready", 0, 0);

    public string Summary => State switch
    {
        ToolState.Ready => "Installed",
        ToolState.Failed => "Download failed",
        ToolState.Downloading { Total: > 0 } d => $"Downloading, {d.Done * 100 / d.Total}%",
        _ => "Downloading",
    };

    // Background yt-dlp updates also report progress; those stay silent once the tools are ready.
    public void Progress(ToolState next)
    {
        if (State is not ToolState.Ready) State = next;
    }

    public void Retry() => _ = ToolInstaller.EnsureInstalled().ContinueWith(_ => { });
}

// AnyCast downloads its own ffmpeg, ffprobe and yt-dlp. ffmpeg is pinned by checksum. yt-dlp follows its latest release,
// checked against the release's own checksums, because sites change and old copies stop finding videos.
static class ToolInstaller
{
    private const string FFmpegUrl = "https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip";
    private const string FFmpegSha256 = "b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd";
    private const string YtdlpReleases = "https://github.com/yt-dlp/yt-dlp/releases";

    public static readonly HttpClient Http = CreateClient();
    private static Task? installing;
    private static readonly object Gate = new();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"AnyCast/{Updater.CurrentVersion}");
        return client;
    }

    public static bool IsComplete => Tools.FFmpeg is not null && Tools.FFprobe is not null && Tools.Ytdlp is not null;

    public static async Task EnsureInstalled()
    {
        if (IsComplete)
        {
            Report(new ToolState.Ready());
            await Encoders.Detect();
            return;
        }
        Task task;
        lock (Gate) task = installing ??= InstallMissing();
        try
        {
            await task;
            Report(new ToolState.Ready());
            await Encoders.Detect();
        }
        catch (Exception error)
        {
            Report(new ToolState.Failed(error.Message));
            throw;
        }
        finally
        {
            lock (Gate) if (installing == task) installing = null;
        }
    }

    private static void Report(ToolState state) => App.OnMain(() => ToolStatus.Shared.State = state);

    public static async Task UpdateYtdlpIfDue()
    {
        if (Tools.Ytdlp != Tools.ManagedPath("yt-dlp.exe")) return;
        var last = new DateTime(Store.Get("ytdlpChecked", 0L), DateTimeKind.Utc);
        if (DateTime.UtcNow - last < TimeSpan.FromDays(1)) return;
        try
        {
            await InstallYtdlp();
            Store.Set("ytdlpChecked", DateTime.UtcNow.Ticks);
        }
        catch (Exception error)
        {
            Log.Write($"yt-dlp update failed: {error.Message}");
        }
    }

    private static async Task InstallMissing()
    {
        Directory.CreateDirectory(Paths.Bin);
        try
        {
            if (Tools.Find("ffmpeg.exe") is null || Tools.Find("ffprobe.exe") is null)
            {
                var zip = await Download(FFmpegUrl, "Downloading ffmpeg");
                try
                {
                    if (Sha256(zip) != FFmpegSha256) throw new Failure("ffmpeg download was damaged");
                    using var archive = ZipFile.OpenRead(zip);
                    foreach (var name in new[] { "ffmpeg.exe", "ffprobe.exe" })
                    {
                        var entry = archive.Entries.First(e => e.FullName.EndsWith("/bin/" + name, StringComparison.OrdinalIgnoreCase));
                        ExtractAtomically(entry, Tools.ManagedPath(name));
                    }
                    Log.Write("installed ffmpeg");
                }
                finally { File.Delete(zip); }
            }
            if (Tools.Ytdlp is null)
            {
                await InstallYtdlp();
                Store.Set("ytdlpChecked", DateTime.UtcNow.Ticks);
            }
        }
        catch (Failure) { throw; }
        catch (Exception error)
        {
            Log.Write($"tool install failed: {error.Message}");
            throw new Failure("AnyCast couldn't download its video tools. Check your internet connection and try again.");
        }
    }

    private static async Task InstallYtdlp()
    {
        var latest = await LatestYtdlpTag();
        if (latest == Store.Get("ytdlpVersion", "") && Tools.Ytdlp is not null) return;
        var sums = await Http.GetStringAsync($"{YtdlpReleases}/download/{latest}/SHA2-256SUMS");
        var expected = sums.Split('\n').FirstOrDefault(line => line.TrimEnd().EndsWith(" yt-dlp.exe"))?.Split(' ')[0]
            ?? throw new Failure("yt-dlp release has no checksum");
        var file = await Download($"{YtdlpReleases}/download/{latest}/yt-dlp.exe", "Downloading yt-dlp");
        if (Sha256(file) != expected)
        {
            File.Delete(file);
            throw new Failure("yt-dlp download was damaged");
        }
        File.Move(file, Tools.ManagedPath("yt-dlp.exe"), overwrite: true);
        Store.Set("ytdlpVersion", latest);
        Log.Write($"installed yt-dlp {latest}");
        // Defender scans a new executable on its first run, which can take a while; doing it now keeps the first cast fast.
        App.OnMain(() => ToolStatus.Shared.Progress(new ToolState.Downloading("Checking yt-dlp", 0, 0)));
        try { await Tools.Run(Tools.Ytdlp, ["--version"]); } catch (Failure) { }
    }

    private static async Task<string> LatestYtdlpTag()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await Http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Str("tag_name") ?? throw new Failure("Couldn't find the latest yt-dlp");
    }

    // A null step downloads quietly.
    public static async Task<string> Download(string url, string? step)
    {
        var saved = Path.Combine(Path.GetTempPath(), $"anycast-download-{Guid.NewGuid():N}");
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? 0;
        await using var source = await response.Content.ReadAsStreamAsync();
        await using var target = File.Create(saved);
        var buffer = new byte[1 << 16];
        long done = 0;
        var lastReport = DateTime.MinValue;
        int read;
        while ((read = await source.ReadAsync(buffer)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read));
            done += read;
            if (step is not null && DateTime.UtcNow - lastReport > TimeSpan.FromMilliseconds(200))
            {
                lastReport = DateTime.UtcNow;
                var state = new ToolState.Downloading(step, done, total);
                App.OnMain(() => ToolStatus.Shared.Progress(state));
            }
        }
        return saved;
    }

    public static string Sha256(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    // Unpacks next to the target first, so a half-finished extract never replaces a working copy.
    private static void ExtractAtomically(ZipArchiveEntry entry, string target)
    {
        var staging = target + ".staging";
        entry.ExtractToFile(staging, overwrite: true);
        File.Move(staging, target, overwrite: true);
    }
}
