using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace AnyCast;

// Moving a window to another screen usually ends the page's video full screen, and pages only re-enter it from a real click or key.
// Most web players (YouTube, Vimeo, Plyr, video.js, Chrome's own controls) treat a double-click on the video as full screen, many also use F.
static class VideoFullscreen
{
    private const int GridWidth = 160, GridHeight = 90;

    // Clicks and keys go to whatever app is in front, so the video's app is brought forward before each one.
    // F toggles full screen on most players, so it's only pressed once the video has had time to grow and clearly hasn't.
    // Right after a window move, the maximize animation changes the whole screen and looks like a full screen video,
    // so the screen settles first and "already full screen" needs two separate looks.
    public static async Task Restore(Rectangle screen, IntPtr hwnd, CancellationToken cancel = default)
    {
        await Task.Delay(1500, cancel);
        var found = await MovingRegion(screen) ?? await RegionAfterInput(screen);
        if (found is not { } video)
        {
            Log.Write("video full screen: no playing video found");
            return;
        }
        Log.Write($"video full screen: video at {video} on {screen}");
        if (FillsScreen(video, screen))
        {
            if (await RegionAfterInput(screen) is not { } again) return;
            if (FillsScreen(again, screen))
            {
                Log.Write("video full screen: already full screen");
                return;
            }
            video = again;
        }

        if (!await BringForward(hwnd, cancel))
        {
            Log.Write("video full screen: skipped, the app didn't come forward");
            return;
        }
        DoubleClick(new Point(video.X + video.Width / 2, video.Y + video.Height / 2));
        if (await Filled(screen))
        {
            Log.Write("video full screen: restored with double-click");
            return;
        }

        if (!await BringForward(hwnd, cancel))
        {
            Log.Write("video full screen: skipped F, the app didn't come forward");
            return;
        }
        PressF();
        Log.Write($"video full screen: {(await Filled(screen) ? "restored with F" : "page didn't respond")}");
    }

    // The largest moving area inside a window, as a crop in that window's own pixels.
    public static async Task<RectangleF?> VideoCrop(IntPtr hwnd)
    {
        var frame = Native.Frame(hwnd);
        if (frame.Width < 200 || frame.Height < 150) return null;
        if (await MovingRegion(frame, attempts: 8) is not { } region) return null;
        if (FillsScreen(region, frame)) return null;
        return new RectangleF(region.X - frame.X, region.Y - frame.Y, region.Width, region.Height);
    }

    private static async Task<bool> BringForward(IntPtr hwnd, CancellationToken cancel)
    {
        if (cancel.IsCancellationRequested) return false;
        var pid = Native.ProcessId(hwnd);
        if (Desktop.ForegroundPid() == pid) return true;
        Desktop.Activate(hwnd);
        for (var i = 0; i < 10 && Desktop.ForegroundPid() != pid; i++) await Task.Delay(100);
        return Desktop.ForegroundPid() == pid;
    }

    // Some players animate into full screen, so a second look avoids pressing F, which would toggle it back out.
    private static async Task<bool> Filled(Rectangle screen)
    {
        for (var i = 0; i < 2; i++)
        {
            if (await RegionAfterInput(screen) is { } region && FillsScreen(region, screen)) return true;
        }
        return false;
    }

    private static async Task<Rectangle?> RegionAfterInput(Rectangle screen)
    {
        await Task.Delay(1200);
        var region = await MovingRegion(screen);
        Log.Write($"video full screen: now {(region?.ToString() ?? "nothing moving")}");
        return region;
    }

    private static bool FillsScreen(Rectangle video, Rectangle screen)
    {
        double wide = video.Width / (double)screen.Width, tall = video.Height / (double)screen.Height;
        return (wide >= 0.9 && tall >= 0.5) || (tall >= 0.9 && wide >= 0.5);
    }

    // Diffs a few small screenshots and returns the bounds of the largest area that keeps changing.
    private static async Task<Rectangle?> MovingRegion(Rectangle screen, int attempts = 12)
    {
        var changed = new bool[GridWidth * GridHeight];
        byte[]? previous = null;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (attempt > 0) await Task.Delay(250);
            var pixels = Gray(screen);
            if (previous is not null)
            {
                for (var i = 0; i < pixels.Length; i++)
                    if (Math.Abs(pixels[i] - previous[i]) > 10) changed[i] = true;
            }
            previous = pixels;
            if (attempt >= 3 && LargestRegion(Dilate(changed)) is { } box && box.Width * box.Height > GridWidth * GridHeight / 25)
            {
                double scaleX = screen.Width / (double)GridWidth, scaleY = screen.Height / (double)GridHeight;
                return new Rectangle(screen.X + (int)(box.X * scaleX), screen.Y + (int)(box.Y * scaleY), (int)(box.Width * scaleX), (int)(box.Height * scaleY));
            }
        }
        return null;
    }

    private static byte[] Gray(Rectangle screen)
    {
        using var bitmap = new Bitmap(GridWidth, GridHeight, PixelFormat.Format32bppRgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            var target = graphics.GetHdc();
            var source = Native.GetDC(IntPtr.Zero);
            Native.SetStretchBltMode(target, Native.HALFTONE);
            Native.StretchBlt(target, 0, 0, GridWidth, GridHeight, source, screen.X, screen.Y, screen.Width, screen.Height, Native.SRCCOPY | Native.CAPTUREBLT);
            Native.ReleaseDC(IntPtr.Zero, source);
            graphics.ReleaseHdc(target);
        }
        var data = bitmap.LockBits(new Rectangle(0, 0, GridWidth, GridHeight), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            var raw = new byte[data.Stride * GridHeight];
            Marshal.Copy(data.Scan0, raw, 0, raw.Length);
            var gray = new byte[GridWidth * GridHeight];
            for (var y = 0; y < GridHeight; y++)
            {
                for (var x = 0; x < GridWidth; x++)
                {
                    var i = y * data.Stride + x * 4;
                    gray[y * GridWidth + x] = (byte)((raw[i] * 29 + raw[i + 1] * 150 + raw[i + 2] * 77) >> 8);
                }
            }
            return gray;
        }
        finally { bitmap.UnlockBits(data); }
    }

    private static bool[] Dilate(bool[] mask)
    {
        var result = (bool[])mask.Clone();
        for (var y = 0; y < GridHeight; y++)
        {
            for (var x = 0; x < GridWidth; x++)
            {
                if (!mask[y * GridWidth + x]) continue;
                for (var dy = -2; dy <= 2; dy++)
                {
                    for (var dx = -2; dx <= 2; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        if (nx >= 0 && ny >= 0 && nx < GridWidth && ny < GridHeight) result[ny * GridWidth + nx] = true;
                    }
                }
            }
        }
        return result;
    }

    private static Rectangle? LargestRegion(bool[] mask)
    {
        var seen = new bool[mask.Length];
        (int Count, Rectangle Box)? best = null;
        for (var start = 0; start < mask.Length; start++)
        {
            if (!mask[start] || seen[start]) continue;
            var stack = new Stack<int>([start]);
            seen[start] = true;
            int count = 0, minX = int.MaxValue, minY = int.MaxValue, maxX = 0, maxY = 0;
            while (stack.TryPop(out var i))
            {
                count++;
                int x = i % GridWidth, y = i / GridWidth;
                (minX, minY, maxX, maxY) = (Math.Min(minX, x), Math.Min(minY, y), Math.Max(maxX, x), Math.Max(maxY, y));
                foreach (var (nx, ny) in new[] { (x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1) })
                {
                    if (nx < 0 || ny < 0 || nx >= GridWidth || ny >= GridHeight) continue;
                    var n = ny * GridWidth + nx;
                    if (mask[n] && !seen[n])
                    {
                        seen[n] = true;
                        stack.Push(n);
                    }
                }
            }
            if (count > (best?.Count ?? 0)) best = (count, Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1));
        }
        return best?.Box;
    }

    private static void DoubleClick(Point point)
    {
        Native.GetCursorPos(out var original);
        Native.SetCursorPos(point.X, point.Y);
        Thread.Sleep(100);
        for (var click = 0; click < 2; click++)
        {
            Mouse(Native.MOUSEEVENTF_LEFTDOWN);
            Mouse(Native.MOUSEEVENTF_LEFTUP);
            Thread.Sleep(60);
        }
        Native.SetCursorPos(original.X, original.Y);
    }

    private static void Mouse(uint flags)
    {
        var input = new Native.INPUT { type = Native.INPUT_MOUSE, u = new Native.InputUnion { mi = new Native.MOUSEINPUT { dwFlags = flags } } };
        Native.SendInput(1, [input], Marshal.SizeOf<Native.INPUT>());
    }

    private static void PressF() => Native.Keys((Native.VK_F, false), (Native.VK_F, true));
}
