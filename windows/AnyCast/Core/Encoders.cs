namespace AnyCast;

// The Mac version always has VideoToolbox. Windows PCs have one of three GPU vendors' encoders, or none,
// so the first one that actually encodes a test frame is used, and remembered per ffmpeg build.
static class Encoders
{
    private static readonly string[] Candidates = ["h264_nvenc", "h264_qsv", "h264_amf", "h264_mf", "libx264"];
    private static string? chosen;

    public static string H264 => chosen ?? Store.Get("encoder", "libx264");

    public static async Task Detect()
    {
        var ffmpeg = Tools.FFmpeg;
        if (ffmpeg is null) return;
        var stamp = $"{ffmpeg}|{File.GetLastWriteTimeUtc(ffmpeg).Ticks}";
        if (Store.Get("encoderFor", "") == stamp)
        {
            chosen = Store.Get("encoder", "libx264");
            return;
        }
        foreach (var candidate in Candidates)
        {
            chosen = candidate;
            try
            {
                // The live settings are part of the test, since a driver can accept the encoder but reject low-latency mode.
                await Tools.Run(ffmpeg, ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=black:s=1280x720:r=30",
                    "-frames:v", "10", "-pix_fmt", "nv12", .. Live(4_000_000, 30), "-f", "null", "-"], timeout: 20);
                break;
            }
            catch (Failure error)
            {
                Log.Write($"encoder {candidate} unavailable: {error.Message}");
                chosen = null;
            }
        }
        chosen ??= "libx264";
        Store.Set("encoder", chosen);
        Store.Set("encoderFor", stamp);
        Log.Write($"using encoder {chosen}");
    }

    public static string Label => H264 switch
    {
        "h264_nvenc" => "NVIDIA NVENC",
        "h264_qsv" => "Intel Quick Sync",
        "h264_amf" => "AMD AMF",
        "h264_mf" => "Windows Media Foundation",
        _ => "Software (x264)",
    };

    // Live streams trade a little compression for no lookahead and no reordered frames, so each frame leaves the encoder at once.
    public static string[] Live(long bitrate, int fps)
    {
        string[] tuning = H264 switch
        {
            "h264_nvenc" => ["-preset", "p2", "-tune", "ull", "-zerolatency", "1", "-rc", "cbr", "-delay", "0"],
            "h264_qsv" => ["-preset", "veryfast", "-async_depth", "1", "-look_ahead", "0"],
            "h264_amf" => ["-usage", "ultralowlatency", "-quality", "speed", "-rc", "cbr"],
            "h264_mf" => ["-scenario", "display_remoting", "-rate_control", "cbr"],
            _ => ["-preset", "veryfast", "-tune", "zerolatency"],
        };
        return ["-c:v", H264, .. tuning, "-profile:v", "high", "-bf", "0",
            "-b:v", bitrate.ToString(), "-maxrate", (bitrate * 5 / 4).ToString(), "-bufsize", bitrate.ToString(), "-g", fps.ToString()];
    }

    public static string[] Quality(long bitrate)
    {
        string[] tuning = H264 switch
        {
            "h264_nvenc" => ["-preset", "p5"],
            "h264_qsv" => ["-preset", "medium"],
            "h264_amf" => ["-quality", "quality"],
            "h264_mf" => [],
            _ => ["-preset", "fast"],
        };
        return ["-c:v", H264, .. tuning, "-profile:v", "high",
            "-b:v", bitrate.ToString(), "-maxrate", (bitrate * 3 / 2).ToString(), "-bufsize", (bitrate * 2).ToString(), "-g", "60"];
    }
}
