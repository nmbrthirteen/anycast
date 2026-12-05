using System.Drawing;
using System.Drawing.Imaging;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Windows.Graphics.Capture;

namespace AnyCast;

abstract record MirrorKind
{
    public sealed record Display(string Device) : MirrorKind;
    public sealed record Window(IntPtr Handle) : MirrorKind;
    public sealed record Picked(GraphicsCaptureItem Item) : MirrorKind;
}

sealed record MirrorTarget(MirrorKind Kind, string Title, int Pid = 0, RectangleF? Crop = null)
{
    public bool IsScreen => Kind is MirrorKind.Display;
}

sealed record MirrorSettings(int Fps, int BitrateMbps, int MaxHeight, bool ShowsCursor, bool CapturesAudio);

sealed class ScreenMirror
{
    public const int SampleRate = 48_000;

    private readonly object gate = new();
    private GraphicsCapture? capture;
    private LoopbackAudio? loopback;
    private byte[]? latestFrame;
    private bool frameIsNew;
    private readonly List<float> audio = [];
    private StreamClock streamClock = new();
    private (int Frames, int NewFrames, int Padded, int Dropped, int Captured, int Received, int Consumed) stats;
    private int starts;
    private MirrorKind? target;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public MirrorSettings Settings { get; private set; } = new(30, 12, 1080, true, true);
    public event Action? Stopped;

    public double Speed
    {
        get { lock (gate) return streamClock.Speed; }
        set { lock (gate) streamClock.Speed = value; }
    }

    public double StreamSeconds { get { lock (gate) return streamClock.Now(); } }
    public IntPtr? WindowHandle { get { lock (gate) return (target as MirrorKind.Window)?.Handle; } }
    public string? DisplayDevice { get { lock (gate) return (target as MirrorKind.Display)?.Device; } }

    public string TakeStats()
    {
        lock (gate)
        {
            var s = stats;
            stats = default;
            return $"audio in {s.Received} out {s.Consumed} | captured {s.Captured} frames, wrote {s.Frames} ({s.NewFrames} new), audio padded {s.Padded} dropped {s.Dropped} samples, ring {audio.Count / 2}";
        }
    }

    public static List<MirrorTarget> Targets()
    {
        var displays = Desktop.Displays();
        var own = Environment.ProcessId;
        var screens = displays.Select((d, i) => new MirrorTarget(new MirrorKind.Display(d.Device), displays.Count > 1 ? $"Entire screen {i + 1}" : "Entire screen"));
        var windows = Desktop.Windows()
            .Where(w => !w.Cloaked && !w.Minimized && w.Pid != own && w.Frame.Width > 200 && w.Frame.Height > 150)
            .Select(w =>
            {
                var app = Desktop.AppName(w.Pid);
                var title = w.Title == app || w.Title.EndsWith(app) ? w.Title : $"{app}: {w.Title}";
                return new MirrorTarget(new MirrorKind.Window(w.Handle), title.Length > 70 ? title[..70] : title, w.Pid);
            });
        return [.. screens, .. windows];
    }

    // Picture in picture floats above every other window, so it keeps rendering while you work.
    public static bool IsPictureInPicture(string? title) =>
        title is not null && (title.Contains("picture in picture", StringComparison.OrdinalIgnoreCase) || title.Contains("picture-in-picture", StringComparison.OrdinalIgnoreCase));

    public static MirrorTarget? FrontWindow(int pid)
    {
        var windows = Desktop.Windows().Where(w => w.Pid == pid && !w.Cloaked && !w.Minimized && w.Frame.Height > 150).ToList();
        var window = windows.FirstOrDefault(w => IsPictureInPicture(w.Title)) ?? windows.FirstOrDefault();
        return window is null ? null : new MirrorTarget(new MirrorKind.Window(window.Handle), $"{Desktop.AppName(pid)}: {window.Title}", pid);
    }

    // Windows on another virtual desktop are cloaked, and cloaked windows send no frames.
    public static bool HasWindowOnOtherDesktop(int pid) =>
        Desktop.Windows().Any(w => w.Pid == pid && w.Cloaked && !w.Minimized && w.Frame.Height > 200);

    public static bool IsOnScreen(IntPtr hwnd) => Native.IsWindow(hwnd) && !Native.IsIconic(hwnd) && !Native.IsCloaked(hwnd);

    public static BitmapSource? Thumbnail(MirrorTarget target)
    {
        try
        {
            using var bitmap = target.Kind switch
            {
                MirrorKind.Display d when Desktop.Display(d.Device) is { } display => Grab(display.Bounds, 360),
                MirrorKind.Window w => GrabWindow(w.Handle, 360),
                _ => null,
            };
            return bitmap is null ? null : ToBitmapSource(bitmap);
        }
        catch (Exception) { return null; }
    }

    public static Bitmap Grab(Rectangle bounds, int width)
    {
        var height = Math.Max(1, bounds.Height * width / Math.Max(bounds.Width, 1));
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        using var graphics = Graphics.FromImage(bitmap);
        var target = graphics.GetHdc();
        var screen = Native.GetDC(IntPtr.Zero);
        Native.SetStretchBltMode(target, Native.HALFTONE);
        Native.StretchBlt(target, 0, 0, width, height, screen, bounds.X, bounds.Y, bounds.Width, bounds.Height, Native.SRCCOPY | Native.CAPTUREBLT);
        Native.ReleaseDC(IntPtr.Zero, screen);
        graphics.ReleaseHdc(target);
        return bitmap;
    }

    // PrintWindow with full content renders GPU-drawn windows like browsers, even when other windows cover them.
    private static Bitmap? GrabWindow(IntPtr hwnd, int width)
    {
        if (!Native.GetWindowRect(hwnd, out var rect) || rect.Width <= 0 || rect.Height <= 0) return null;
        using var full = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppRgb);
        using (var graphics = Graphics.FromImage(full))
        {
            var hdc = graphics.GetHdc();
            var ok = Native.PrintWindow(hwnd, hdc, Native.PW_RENDERFULLCONTENT);
            graphics.ReleaseHdc(hdc);
            if (!ok) return null;
        }
        var height = Math.Max(1, rect.Height * width / rect.Width);
        var scaled = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        using (var graphics = Graphics.FromImage(scaled))
        {
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
            graphics.DrawImage(full, 0, 0, width, height);
        }
        return scaled;
    }

    private static BitmapSource ToBitmapSource(Bitmap bitmap)
    {
        var handle = bitmap.GetHbitmap();
        try
        {
            var source = Imaging.CreateBitmapSourceFromHBitmap(handle, IntPtr.Zero, System.Windows.Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        finally { DeleteObject(handle); }
    }

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    public static async Task<MirrorTarget?> PickWithSystemPicker(IntPtr owner)
    {
        var picker = new GraphicsCapturePicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, owner);
        var item = await picker.PickSingleItemAsync();
        return item is null ? null : new MirrorTarget(new MirrorKind.Picked(item), item.DisplayName);
    }

    // Starts can overlap (a capture restart racing a display change). Only the newest one keeps its capture.
    public void Start(MirrorTarget target, MirrorSettings settings)
    {
        int generation;
        lock (gate) generation = ++starts;
        TearDown();
        var item = target.Kind switch
        {
            MirrorKind.Display d => CaptureInterop.ForMonitor((Desktop.Display(d.Device) ?? throw new Failure("Screen not found")).Handle),
            MirrorKind.Window w => Native.IsWindow(w.Handle) ? CaptureInterop.ForWindow(w.Handle) : throw new Failure("That window is gone"),
            MirrorKind.Picked p => p.Item,
            _ => throw new Failure("Nothing to capture"),
        };
        var region = target.Crop is { Width: > 100, Height: > 60 } crop ? crop.Size : new SizeF(item.Size.Width, item.Size.Height);
        var (width, height) = GraphicsCapture.FitSize(region, settings.MaxHeight);
        var next = new GraphicsCapture(item, width, height, settings.Fps, settings.ShowsCursor, target.Crop, StoreFrame);
        next.Closed += () => Lost(next);
        var nextAudio = settings.CapturesAudio ? new LoopbackAudio(SampleRate, StoreAudio) : null;
        lock (gate)
        {
            if (starts != generation)
            {
                next.Dispose();
                nextAudio?.Dispose();
                throw new OperationCanceledException();
            }
            capture = next;
            loopback = nextAudio;
            Settings = settings;
            this.target = target.Kind;
            (Width, Height) = (width, height);
        }
    }

    // Also cancels a start that is still in progress.
    public void Stop()
    {
        lock (gate) starts++;
        TearDown();
    }

    private void TearDown()
    {
        GraphicsCapture? old;
        LoopbackAudio? oldAudio;
        lock (gate)
        {
            (old, oldAudio) = (capture, loopback);
            (capture, loopback, target, latestFrame) = (null, null, null, null);
            audio.Clear();
        }
        old?.Dispose();
        oldAudio?.Dispose();
    }

    private void Lost(GraphicsCapture lost)
    {
        lock (gate)
        {
            if (capture != lost) return;
            capture = null;
        }
        App.OnMain(() => Stopped?.Invoke());
    }

    public IStreamProducer MakeProducer() => new MirrorEncoder(this);

    private void StoreFrame(byte[] frame)
    {
        lock (gate)
        {
            if (frame.Length != Width * Height * 3 / 2) return;
            latestFrame = frame;
            frameIsNew = true;
            stats.Captured++;
        }
    }

    private void StoreAudio(float[] samples)
    {
        lock (gate)
        {
            stats.Received += samples.Length / 2;
            audio.AddRange(samples);
            var cap = SampleRate * 2 * 2;
            if (audio.Count > cap)
            {
                stats.Dropped += (audio.Count - cap) / 2;
                audio.RemoveRange(0, audio.Count - cap);
            }
        }
    }

    public byte[]? CurrentFrame(int count, int width, int height)
    {
        lock (gate)
        {
            if (latestFrame is null || width != Width || height != Height) return null;
            stats.Frames += count;
            if (frameIsNew) stats.NewFrames++;
            frameIsNew = false;
            return latestFrame;
        }
    }

    public StreamClock MarkEncoderStart()
    {
        lock (gate) return streamClock = new StreamClock();
    }

    public float[] TakeAudio(int frames)
    {
        lock (gate)
        {
            // Keep only a small cushion so sound stays in step with the picture.
            var maxBacklog = SampleRate * 2 * 3 / 10;
            if (audio.Count > maxBacklog)
            {
                var excess = audio.Count - SampleRate * 2 / 10;
                stats.Dropped += excess / 2;
                audio.RemoveRange(0, excess);
            }
            var wanted = frames * 2;
            var available = Math.Min(wanted, audio.Count);
            stats.Consumed += frames;
            var chunk = new float[wanted];
            audio.CopyTo(0, chunk, 0, available);
            audio.RemoveRange(0, available);
            stats.Padded += (wanted - available) / 2;
            return chunk;
        }
    }

    public void ClearAudio()
    {
        lock (gate) audio.Clear();
    }
}

// Both inputs are fed on a wall clock, padding with repeated frames and silence, so ffmpeg sees constant-rate streams that stay in sync.
sealed class MirrorEncoder : IStreamProducer
{
    private readonly ScreenMirror mirror;
    private readonly string pipeName = $"anycast-audio-{Guid.NewGuid():N}";
    private readonly FFmpegProducer ffmpeg;
    private volatile bool running;
    // ffmpeg reads raw frames of this exact size, so frames from a capture restarted at another size are never written.
    private readonly int width, height;

    public MirrorEncoder(ScreenMirror mirror)
    {
        this.mirror = mirror;
        (width, height) = (mirror.Width, mirror.Height);
        var s = mirror.Settings;
        long bitrate = s.BitrateMbps * 1_000_000L;
        ffmpeg = new FFmpegProducer([
            // Color tags go on the input; on the output they force a software color conversion of every frame.
            "-f", "rawvideo", "-pix_fmt", "nv12", "-s", $"{width}x{height}", "-framerate", s.Fps.ToString(),
            "-color_range", "tv", "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709", "-i", "pipe:0",
            "-f", "f32le", "-ar", ScreenMirror.SampleRate.ToString(), "-ac", "2", "-i", $@"\\.\pipe\{pipeName}",
            .. Encoders.Live(bitrate, s.Fps),
            "-c:a", "aac", "-b:a", "256k",
            // Constant mux rate pads still screens with null packets so the TV's byte-sized buffer fills in under a second.
            // It only needs to cover the encoder's peak rate, since every padded bit is Wi-Fi traffic.
            "-f", "mpegts", "-muxrate", (bitrate * 4 / 3 + 512_000).ToString(), "-pcr_period", "20",
            "-flush_packets", "1", "-muxdelay", "0", "-muxpreload", "0", "pipe:1",
        ]);
    }

    public Stream Start()
    {
        // The pipe exists before ffmpeg starts, since ffmpeg opens it as an ordinary file and fails if it's missing.
        var audioPipe = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 1 << 16);
        Stream output;
        try { output = ffmpeg.Start(); }
        catch (Exception)
        {
            audioPipe.Dispose();
            throw;
        }
        var videoInput = ffmpeg.Input ?? throw new Failure("Encoder did not start");
        running = true;
        mirror.ClearAudio();
        var clock = mirror.MarkEncoderStart();
        var fps = mirror.Settings.Fps;

        new Thread(() =>
        {
            // Every due frame is written, black until capture starts, so video time never falls behind the audio.
            var black = new byte[width * height * 3 / 2];
            Array.Fill(black, (byte)16, 0, width * height);
            Array.Fill(black, (byte)128, width * height, width * height / 2);
            long written = 0;
            while (running)
            {
                var due = (long)(clock.Now() * fps) - written;
                if (due > 0)
                {
                    var frame = mirror.CurrentFrame((int)due, width, height) ?? black;
                    for (var i = 0; i < due && running; i++)
                    {
                        try { videoInput.Write(frame); }
                        catch (Exception) { running = false; break; }
                        written++;
                    }
                    try { videoInput.Flush(); } catch (Exception) { running = false; }
                }
                Thread.Sleep(Math.Max(1, 500 / fps));
            }
            try { videoInput.Dispose(); } catch (Exception) { }
        }) { IsBackground = true, Name = "mirror video", Priority = ThreadPriority.AboveNormal }.Start();

        new Thread(() =>
        {
            try { audioPipe.WaitForConnection(); }
            catch (Exception) { return; }
            long written = 0;
            var bytes = Array.Empty<byte>();
            while (running)
            {
                var due = (long)(clock.Now() * ScreenMirror.SampleRate) - written;
                if (due > 0)
                {
                    var samples = mirror.TakeAudio((int)due);
                    if (bytes.Length != samples.Length * 4) bytes = new byte[samples.Length * 4];
                    Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
                    try { audioPipe.Write(bytes); }
                    catch (Exception) { break; }
                    written += due;
                }
                Thread.Sleep(10);
            }
            audioPipe.Dispose();
        }) { IsBackground = true, Name = "mirror audio", Priority = ThreadPriority.AboveNormal }.Start();

        return output;
    }

    public void Stop()
    {
        running = false;
        ffmpeg.Stop();
    }
}

// Stream time can run slower than wall time, which drains the TV's playback buffer and cuts the delay.
sealed class StreamClock
{
    private readonly object gate = new();
    private readonly System.Diagnostics.Stopwatch wall = System.Diagnostics.Stopwatch.StartNew();
    private double lastWall;
    private double stream;
    private double rate = 1;

    public double Speed
    {
        get { lock (gate) return rate; }
        set { lock (gate) { Advance(); rate = value; } }
    }

    public double Now()
    {
        lock (gate)
        {
            Advance();
            return stream;
        }
    }

    private void Advance()
    {
        var now = wall.Elapsed.TotalSeconds;
        stream += (now - lastWall) * rate;
        lastWall = now;
    }
}
