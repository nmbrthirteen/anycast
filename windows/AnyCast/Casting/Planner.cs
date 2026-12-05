using System.Globalization;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace AnyCast;

sealed record TVProfile(int MaxHeight, bool PlaysHEVC)
{
    public bool CanPlayVideo(string? codec, int height)
    {
        if (codec is null) return true;
        string[] codecs = PlaysHEVC ? ["h264", "avc1", "hevc", "hev1", "hvc1"] : ["h264", "avc1"];
        return (MaxHeight == 0 || height <= MaxHeight) && codecs.Any(codec.StartsWith);
    }

    public bool CanPlayAudio(string? codec) =>
        codec is null || new[] { "aac", "mp4a", "mp3", "ac3", "ac-3", "eac3", "ec-3" }.Any(codec.StartsWith);
}

abstract record Source
{
    public sealed record Remote(Uri Url, string Mime) : Source;
    public sealed record File(string Path, string Mime) : Source;
    public sealed record Pipeline(string Mime, string Ext, Func<double, string[]> Arguments) : Source;
    public sealed record Live(Func<IStreamProducer> Make) : Source;

    public bool NeedsFFmpeg => this is Pipeline or Live;
}

enum CastMode { Direct, Original, Remux, Converted, Mirror, Tab }

static class CastModeText
{
    public static string Detail(this CastMode mode) => mode switch
    {
        CastMode.Direct => "TV plays the original stream itself. Your PC can sleep.",
        CastMode.Original => "Original quality, streamed from your PC.",
        CastMode.Remux => "Original quality, repackaged for the TV by your PC.",
        CastMode.Converted => "Converted for your TV at high bitrate.",
        CastMode.Mirror => "Mirroring with sound.",
        _ => "Streaming this tab from the AnyCast extension. It keeps playing on any desktop.",
    };

    public static string Label(this CastMode mode) => mode switch
    {
        CastMode.Direct => "Direct from web",
        CastMode.Original => "Original file",
        CastMode.Remux => "Original quality",
        CastMode.Converted => "Converted",
        CastMode.Mirror => "Mirroring",
        _ => "Browser tab",
    };
}

sealed record CastPlan(string Title, MediaKind Kind, double Duration, CastMode Mode, Source Source)
{
    public (CastMode Mode, Source Source)? Fallback { get; init; }
    public double StartAt { get; init; }
    public bool SeeksByRestart => Source is Source.Pipeline;
}

static class Planner
{
    private static readonly Dictionary<string, string> Mimes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mp4"] = "video/mp4", ["m4v"] = "video/mp4", ["mov"] = "video/quicktime", ["mkv"] = "video/x-matroska",
        ["webm"] = "video/webm", ["avi"] = "video/x-msvideo", ["wmv"] = "video/x-ms-wmv", ["ts"] = "video/mp2t",
        ["m2ts"] = "video/mp2t", ["mpg"] = "video/mpeg", ["mpeg"] = "video/mpeg", ["flv"] = "video/x-flv",
        ["mp3"] = "audio/mpeg", ["m4a"] = "audio/mp4", ["aac"] = "audio/aac", ["flac"] = "audio/flac", ["wav"] = "audio/wav",
        ["ogg"] = "audio/ogg", ["opus"] = "audio/opus", ["wma"] = "audio/x-ms-wma",
        ["jpg"] = "image/jpeg", ["jpeg"] = "image/jpeg", ["png"] = "image/png", ["gif"] = "image/gif", ["bmp"] = "image/bmp",
        ["webp"] = "image/webp", ["heic"] = "image/heic", ["heif"] = "image/heif", ["tif"] = "image/tiff", ["tiff"] = "image/tiff",
    };

    public static string[] FileExtensions => [.. Mimes.Keys];

    public static async Task<CastPlan> PlanFile(string path, TVProfile profile)
    {
        var title = System.IO.Path.GetFileNameWithoutExtension(path);
        var ext = System.IO.Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        var mime = Mimes.GetValueOrDefault(ext, "application/octet-stream");

        if (mime.StartsWith("image/"))
        {
            if (mime is "image/jpeg" or "image/png") return new CastPlan(title, MediaKind.Image, 0, CastMode.Original, new Source.File(path, mime));
            return new CastPlan(title, MediaKind.Image, 0, CastMode.Converted, new Source.File(JpegCopy(path), "image/jpeg"));
        }

        var probe = await ProbeResult.Probe(path);
        var duration = probe?.Duration ?? 0;

        if (probe?.VideoCodec is null && (mime.StartsWith("audio/") || probe?.AudioCodec is not null))
        {
            var direct = new[] { "mp3", "aac", "flac", "pcm_s16le", "pcm_s24le" }.Any(c => probe?.AudioCodec?.StartsWith(c) ?? true);
            if (direct && ext is "mp3" or "m4a" or "aac" or "flac" or "wav")
                return new CastPlan(title, MediaKind.Audio, duration, CastMode.Original, new Source.File(path, mime));
            var source = new Source.Pipeline("audio/mpeg", "mp3", offset =>
                ["-ss", offset.ToString(CultureInfo.InvariantCulture), "-i", path, "-vn", "-c:a", "libmp3lame", "-b:a", "320k", "-f", "mp3", "pipe:1"]);
            return new CastPlan(title, MediaKind.Audio, duration, CastMode.Converted, source);
        }

        if (probe is null)
        {
            if (Tools.FFprobe is null) throw new Failure("AnyCast's video tools are missing. Check your internet connection, then try again.");
            return new CastPlan(title, MediaKind.Video, 0, CastMode.Original, new Source.File(path, mime));
        }

        var videoOK = profile.CanPlayVideo(probe.VideoCodec, probe.Height);
        var audioOK = profile.CanPlayAudio(probe.AudioCodec);
        var mp4Family = probe.FormatName.Contains("mp4") || probe.FormatName.Contains("mov");

        if (videoOK && audioOK && mp4Family)
        {
            return new CastPlan(title, MediaKind.Video, duration, CastMode.Original, new Source.File(path, mime == "video/quicktime" ? "video/mp4" : mime))
            {
                Fallback = (CastMode.Remux, TransportStream([new Input(path)], probe, profile)),
            };
        }
        return new CastPlan(title, MediaKind.Video, duration, videoOK ? CastMode.Remux : CastMode.Converted, TransportStream([new Input(path)], probe, profile));
    }

    public static async Task<CastPlan> PlanWeb(Uri page, TVProfile profile, CancellationToken cancel = default)
    {
        var height = profile.MaxHeight > 0 ? $"[height<={profile.MaxHeight}]" : "";
        var video = profile.PlaysHEVC ? "[vcodec~='^(avc|h264|hev|hvc|hevc)']" : "[vcodec~='^(avc|h264)']";
        const string audio = "[acodec~='^(mp4a|aac|mp3|ac-3|ec-3)']";
        var format = $"bv*{video}{height}+ba{audio}/b{video}{height}/bv*{video}{height}+ba/bv*{height}+ba/b{height}/b";

        string json;
        try
        {
            json = await Tools.Run(Tools.Ytdlp, ["-J", "--no-playlist", "--no-warnings", "-f", format, page.AbsoluteUri], cancel: cancel);
        }
        catch (Failure failure)
        {
            throw new Failure(Friendly(failure.Message));
        }
        using var document = JsonDocument.Parse(json);
        var info = document.RootElement;
        var title = info.Str("title") ?? page.Host;
        var duration = info.Num("duration");
        var formats = info.TryGetProperty("requested_formats", out var requested) && requested.ValueKind == JsonValueKind.Array
            ? requested.EnumerateArray().Select(f => f.Clone()).ToList()
            : [info.Clone()];
        var inputs = formats.Select(Input.FromFormat).OfType<Input>().ToList();
        if (inputs.Count == 0) throw new Failure("No playable stream found on this page");

        var videoFormat = formats.FirstOrDefault(f => (f.Str("vcodec") ?? "none") != "none", formats[0]);
        var audioFormat = formats.FirstOrDefault(f => (f.Str("acodec") ?? "none") != "none");
        var probe = new ProbeResult
        {
            VideoCodec = videoFormat.Str("vcodec") is { } v && v != "none" ? v : null,
            AudioCodec = audioFormat.ValueKind != JsonValueKind.Undefined && audioFormat.Str("acodec") is { } a && a != "none" ? a : null,
            Height = (int)videoFormat.Num("height"),
            VideoBitrate = (long)(videoFormat.Num("tbr") * 1000),
            Duration = duration,
        };

        var videoOK = profile.CanPlayVideo(probe.VideoCodec, probe.Height);
        var relay = TransportStream(inputs, probe, profile);
        var relayMode = videoOK && profile.CanPlayAudio(probe.AudioCodec) ? CastMode.Remux : CastMode.Converted;

        if (formats.Count == 1)
        {
            var single = formats[0];
            var isProgressive = single.Str("protocol") is "https" or "http";
            var isMP4 = single.Str("ext") == "mp4";
            var needsCookies = single.TryGetProperty("http_headers", out var h) && h.ValueKind == JsonValueKind.Object && h.TryGetProperty("Cookie", out _);
            if (isProgressive && isMP4 && !needsCookies && relayMode == CastMode.Remux && Uri.TryCreate(single.Str("url"), UriKind.Absolute, out var url))
            {
                return new CastPlan(title, MediaKind.Video, duration, CastMode.Direct, new Source.Remote(url, "video/mp4")) { Fallback = (CastMode.Remux, relay) };
            }
        }
        return new CastPlan(title, MediaKind.Video, duration, relayMode, relay);
    }

    private static string Friendly(string ytdlpError)
    {
        var text = ytdlpError.ToLowerInvariant();
        if (text.Contains("unsupported url") || text.Contains("no video") || text.Contains("unable to download webpage"))
            return "AnyCast couldn't find a video on this page.";
        if (text.Contains("sign in") || text.Contains("login") || text.Contains("private"))
            return "This video needs you to be signed in, so AnyCast can't fetch it.";
        if (text.Contains("drm")) return "This video is copy-protected, so it can't be cast.";
        return ytdlpError.Replace("ERROR: ", "");
    }

    public sealed record Input(string Url, string? Headers = null)
    {
        public static Input? FromFormat(JsonElement format)
        {
            if (format.Str("url") is not { } url) return null;
            string? headers = null;
            if (format.TryGetProperty("http_headers", out var h) && h.ValueKind == JsonValueKind.Object)
            {
                var lines = h.EnumerateObject().Select(p => $"{p.Name}: {p.Value.GetString()}\r\n").ToList();
                if (lines.Count > 0) headers = string.Concat(lines);
            }
            return new Input(url, headers);
        }
    }

    public static Source TransportStream(List<Input> inputs, ProbeResult probe, TVProfile profile)
    {
        var videoOK = profile.CanPlayVideo(probe.VideoCodec, probe.Height);
        var audioOK = profile.CanPlayAudio(probe.AudioCodec);
        var targetHeight = profile.MaxHeight > 0 ? Math.Min(probe.Height, profile.MaxHeight) : probe.Height;
        var bitrate = Math.Max(probe.VideoBitrate * 3 / 2, targetHeight > 1080 ? 40_000_000 : 20_000_000);

        return new Source.Pipeline("video/mpeg", "ts", offset =>
        {
            var args = new List<string>();
            foreach (var input in inputs)
            {
                if (input.Url.StartsWith("http")) args.AddRange(["-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_delay_max", "5"]);
                if (input.Headers is not null) args.AddRange(["-headers", input.Headers]);
                if (offset > 0) args.AddRange(["-ss", offset.ToString("0.00", CultureInfo.InvariantCulture)]);
                args.AddRange(["-i", input.Url]);
            }
            args.AddRange(inputs.Count > 1 ? ["-map", "0:v:0", "-map", "1:a:0"] : ["-map", "0:v:0?", "-map", "0:a:0?"]);
            if (videoOK)
            {
                args.AddRange(["-c:v", "copy"]);
            }
            else
            {
                var filters = new List<string> { "format=nv12" };
                if (profile.MaxHeight > 0 && probe.Height > profile.MaxHeight) filters.Insert(0, $"scale=-2:{profile.MaxHeight}");
                args.AddRange(["-vf", string.Join(',', filters), .. Encoders.Quality(bitrate)]);
            }
            args.AddRange(audioOK ? ["-c:a", "copy"] : ["-c:a", "aac", "-b:a", "320k", "-ac", "2"]);
            args.AddRange(["-f", "mpegts", "-mpegts_flags", "+resend_headers", "-muxdelay", "0", "pipe:1"]);
            return [.. args];
        });
    }

    private static string JpegCopy(string path)
    {
        BitmapSource image;
        try
        {
            var decoder = BitmapDecoder.Create(new Uri(path), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            image = decoder.Frames[0];
        }
        catch (Exception) { throw new Failure("Could not read image"); }
        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "anycast-images");
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(folder);
        var output = System.IO.Path.Combine(folder, Guid.NewGuid().ToString("N") + ".jpg");
        var encoder = new JpegBitmapEncoder { QualityLevel = 97 };
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = System.IO.File.Create(output);
        encoder.Save(stream);
        return output;
    }
}
