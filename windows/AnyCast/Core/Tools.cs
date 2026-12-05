using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace AnyCast;

sealed class Failure(string message) : Exception(message);

static class Tools
{
    public static string? FFmpeg => Find("ffmpeg.exe");
    public static string? FFprobe => Find("ffprobe.exe");
    public static string? Ytdlp => Find("yt-dlp.exe");

    public static string ManagedPath(string name) => Path.Combine(Paths.Bin, name);

    public static string? Find(string name)
    {
        var managed = ManagedPath(name);
        if (File.Exists(managed)) return managed;
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        return path.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir.Trim(), name))
            .FirstOrDefault(File.Exists);
    }

    public static ProcessStartInfo StartInfo(string path, IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }

    // Cancelling or hitting the timeout ends the process, so a hung yt-dlp can't block casting.
    public static async Task<string> Run(string? path, IEnumerable<string> arguments, double timeout = 120, CancellationToken cancel = default)
    {
        if (path is null) throw new Failure("AnyCast is still downloading its video tools. Try again in a minute.");
        using var process = Process.Start(StartInfo(path, arguments)) ?? throw new Failure($"Couldn't start {Path.GetFileName(path)}");
        ChildProcesses.Adopt(process);
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, timer.Token);
        // Both pipes drain at once so a full stderr buffer can't stall the process while stdout is read.
        var output = process.StandardOutput.ReadToEndAsync(linked.Token);
        var errors = process.StandardError.ReadToEndAsync(linked.Token);
        try
        {
            await process.WaitForExitAsync(linked.Token);
            await Task.WhenAll(output, errors);
        }
        catch (OperationCanceledException)
        {
            End(process);
            cancel.ThrowIfCancellationRequested();
            throw new Failure($"{Path.GetFileNameWithoutExtension(path)} took too long and was stopped");
        }
        if (process.ExitCode == 0) return output.Result;
        var lastLine = errors.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        throw new Failure(lastLine ?? $"exit {process.ExitCode}");
    }

    public static void End(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (Win32Exception) { }
    }
}

// Windows keeps child processes running when their parent dies, so every helper joins a job that closes with AnyCast.
static class ChildProcesses
{
    private static readonly IntPtr Job = Create();

    private static IntPtr Create()
    {
        var job = Native.CreateJobObject(IntPtr.Zero, null);
        var info = new Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = Native.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        var size = Marshal.SizeOf(info);
        var pointer = Marshal.AllocHGlobal(size);
        Marshal.StructureToPtr(info, pointer, false);
        Native.SetInformationJobObject(job, Native.JobObjectExtendedLimitInformation, pointer, (uint)size);
        Marshal.FreeHGlobal(pointer);
        return job;
    }

    public static void Adopt(Process process)
    {
        try { Native.AssignProcessToJobObject(Job, process.Handle); } catch (InvalidOperationException) { }
    }
}

interface IStreamProducer
{
    Stream Start();
    void Stop();
}

sealed class FFmpegProducer(IReadOnlyList<string> arguments) : IStreamProducer
{
    private Process? process;
    public Stream? Input { get; private set; }

    public Stream Start()
    {
        var path = Tools.FFmpeg ?? throw new Failure("ffmpeg not found");
        var readsStdin = arguments.Contains("pipe:0");
        var info = Tools.StartInfo(path, ["-hide_banner", "-loglevel", "warning", .. readsStdin ? Array.Empty<string>() : ["-nostdin"], .. arguments]);
        info.RedirectStandardInput = readsStdin;
        var started = Process.Start(info) ?? throw new Failure("ffmpeg did not start");
        ChildProcesses.Adopt(started);
        process = started;
        var log = Log.FFmpegStream();
        _ = started.StandardError.BaseStream.CopyToAsync(log).ContinueWith(_ => log.Dispose());
        if (readsStdin) Input = started.StandardInput.BaseStream;
        return started.StandardOutput.BaseStream;
    }

    public void Stop()
    {
        if (process is not null) Tools.End(process);
    }
}

sealed class ProbeResult
{
    public string? VideoCodec;
    public string? AudioCodec;
    public int Height;
    public double Duration;
    public string FormatName = "";
    public long VideoBitrate;

    public static async Task<ProbeResult?> Probe(string input)
    {
        string json;
        try
        {
            json = await Tools.Run(Tools.FFprobe, ["-v", "error", "-show_entries",
                "stream=codec_type,codec_name,height,bit_rate:format=duration,format_name,bit_rate", "-of", "json", input]);
        }
        catch (Exception) { return null; }
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var result = new ProbeResult();
        if (root.TryGetProperty("streams", out var streams))
        {
            foreach (var stream in streams.EnumerateArray())
            {
                var codec = stream.Str("codec_name");
                switch (stream.Str("codec_type"))
                {
                    case "video" when result.VideoCodec is null && codec != "mjpeg" && codec != "png":
                        result.VideoCodec = codec;
                        result.Height = stream.TryGetProperty("height", out var h) ? h.GetInt32() : 0;
                        result.VideoBitrate = long.TryParse(stream.Str("bit_rate"), out var b) ? b : 0;
                        break;
                    case "audio" when result.AudioCodec is null:
                        result.AudioCodec = codec;
                        break;
                }
            }
        }
        if (root.TryGetProperty("format", out var format))
        {
            result.Duration = double.TryParse(format.Str("duration"), System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0;
            result.FormatName = format.Str("format_name") ?? "";
            if (result.VideoBitrate == 0 && long.TryParse(format.Str("bit_rate"), out var b)) result.VideoBitrate = b;
        }
        return result;
    }
}

static class JsonExtensions
{
    public static string? Str(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public static double Num(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : 0;
}
