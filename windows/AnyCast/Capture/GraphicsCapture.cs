using System.Drawing;
using System.Runtime.InteropServices;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace AnyCast;

static class CaptureInterop
{
    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        IntPtr CreateForWindow([In] IntPtr window, [In] ref Guid iid);
        IntPtr CreateForMonitor([In] IntPtr monitor, [In] ref Guid iid);
    }

    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IDirect3DDxgiInterfaceAccess
    {
        IntPtr GetInterface([In] ref Guid iid);
    }

    private static Guid itemGuid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    public static GraphicsCaptureItem ForWindow(IntPtr hwnd) => Create(interop => interop.CreateForWindow(hwnd, ref itemGuid));
    public static GraphicsCaptureItem ForMonitor(IntPtr monitor) => Create(interop => interop.CreateForMonitor(monitor, ref itemGuid));

    private static GraphicsCaptureItem Create(Func<IGraphicsCaptureItemInterop, IntPtr> make)
    {
        var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
        var interop = factory.AsInterface<IGraphicsCaptureItemInterop>();
        var pointer = make(interop);
        try { return MarshalInterface<GraphicsCaptureItem>.FromAbi(pointer); }
        finally { Marshal.Release(pointer); }
    }

    public static IDirect3DDevice WinRTDevice(ID3D11Device device)
    {
        using var dxgi = device.QueryInterface<IDXGIDevice>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var pointer));
        try { return MarshalInterface<IDirect3DDevice>.FromAbi(pointer); }
        finally { Marshal.Release(pointer); }
    }

    public static ID3D11Texture2D Texture(IDirect3DSurface surface)
    {
        var access = surface.As<IDirect3DDxgiInterfaceAccess>();
        var guid = typeof(ID3D11Texture2D).GUID;
        return new ID3D11Texture2D(access.GetInterface(ref guid));
    }
}

// Captures a window or display with Windows.Graphics.Capture and scales it on the GPU straight into NV12, so only
// encoder-sized frames ever reach the CPU. That's the same frame the Mac gets from ScreenCaptureKit.
sealed class GraphicsCapture : IDisposable
{
    private readonly object gate = new();
    private readonly ID3D11Device device;
    private readonly ID3D11DeviceContext context;
    private readonly ID3D11VideoDevice videoDevice;
    private readonly ID3D11VideoContext1 videoContext;
    private readonly IDirect3DDevice winrtDevice;
    private readonly GraphicsCaptureItem item;
    private readonly Direct3D11CaptureFramePool pool;
    private readonly GraphicsCaptureSession session;
    private readonly ID3D11Texture2D output;
    private readonly ID3D11Texture2D staging;
    private readonly Action<byte[]> onFrame;
    private readonly long minimumInterval;
    private RectangleF? crop;
    private long lastFrame;
    private (int Width, int Height) sourceSize;
    private ID3D11Texture2D? source;
    private ID3D11VideoProcessorEnumerator? enumerator;
    private ID3D11VideoProcessor? processor;
    private ID3D11VideoProcessorInputView? inputView;
    private ID3D11VideoProcessorOutputView? outputView;
    private bool disposed;

    public int Width { get; }
    public int Height { get; }
    public event Action? Closed;

    public static bool IsSupported => GraphicsCaptureSession.IsSupported();

    public GraphicsCapture(GraphicsCaptureItem item, int width, int height, int fps, bool cursor, RectangleF? crop, Action<byte[]> onFrame)
    {
        this.item = item;
        this.crop = crop;
        this.onFrame = onFrame;
        Width = width;
        Height = height;
        minimumInterval = TimeSpan.TicksPerSecond / fps;

        D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out device!, out context!).CheckError();
        using (var multithread = device.QueryInterface<ID3D11Multithread>()) multithread.SetMultithreadProtected(true);
        videoDevice = device.QueryInterface<ID3D11VideoDevice>();
        videoContext = context.QueryInterface<ID3D11VideoContext1>();
        winrtDevice = CaptureInterop.WinRTDevice(device);

        output = device.CreateTexture2D(new Texture2DDescription(Format.NV12, (uint)width, (uint)height, 1, 1, BindFlags.RenderTarget));
        staging = device.CreateTexture2D(new Texture2DDescription(Format.NV12, (uint)width, (uint)height, 1, 1, BindFlags.None,
            ResourceUsage.Staging, CpuAccessFlags.Read));

        pool = Direct3D11CaptureFramePool.CreateFreeThreaded(winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, item.Size);
        pool.FrameArrived += (sender, _) => Arrived(sender);
        item.Closed += (_, _) => Closed?.Invoke();
        session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled = cursor;
        // The yellow capture border and the frame rate cap need Windows 11; older versions keep their defaults.
        try { session.IsBorderRequired = false; } catch (Exception) { }
        try { session.MinUpdateInterval = TimeSpan.FromTicks(minimumInterval); } catch (Exception) { }
        session.StartCapture();
    }

    public static (int Width, int Height) FitSize(SizeF source, int maxHeight)
    {
        var fit = Math.Min(1, Math.Min(maxHeight / source.Height, maxHeight * 16.0 / 9 / source.Width));
        return ((int)(source.Width * fit) & ~1, (int)(source.Height * fit) & ~1);
    }

    private void Arrived(Direct3D11CaptureFramePool sender)
    {
        using var frame = sender.TryGetNextFrame();
        if (frame is null) return;
        var now = DateTime.UtcNow.Ticks;
        lock (gate)
        {
            if (disposed) return;
            var size = frame.ContentSize;
            if (size.Width != sourceSize.Width || size.Height != sourceSize.Height)
            {
                pool.Recreate(winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
                Rebuild(size.Width, size.Height);
            }
            if (now - lastFrame < minimumInterval * 9 / 10) return;
            lastFrame = now;
            using var texture = CaptureInterop.Texture(frame.Surface);
            var bytes = Convert(texture);
            if (bytes is not null) onFrame(bytes);
        }
    }

    // A window resized during capture still fills the same encoder-sized frame, letterboxed, so ffmpeg's input never changes size.
    private void Rebuild(int width, int height)
    {
        ReleaseProcessor();
        sourceSize = (width, height);
        if (width <= 0 || height <= 0) return;
        source = device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)width, (uint)height, 1, 1,
            BindFlags.RenderTarget | BindFlags.ShaderResource));
        var description = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputWidth = (uint)width,
            InputHeight = (uint)height,
            OutputWidth = (uint)Width,
            OutputHeight = (uint)Height,
            Usage = VideoUsage.PlaybackNormal,
        };
        videoDevice.CreateVideoProcessorEnumerator(description, out enumerator).CheckError();
        videoDevice.CreateVideoProcessor(enumerator, 0, out processor).CheckError();
        videoDevice.CreateVideoProcessorInputView(source, enumerator,
            new VideoProcessorInputViewDescription { ViewDimension = VideoProcessorInputViewDimension.Texture2D }, out inputView).CheckError();
        videoDevice.CreateVideoProcessorOutputView(output, enumerator,
            new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D }, out outputView).CheckError();

        var region = SourceRegion(width, height);
        var fit = Math.Min(Width / (double)region.Width, Height / (double)region.Height);
        var (w, h) = ((int)(region.Width * fit), (int)(region.Height * fit));
        var destination = new RawRect((Width - w) / 2, (Height - h) / 2, (Width - w) / 2 + w, (Height - h) / 2 + h);
        videoContext.VideoProcessorSetStreamSourceRect(processor, 0, true, new RawRect(region.Left, region.Top, region.Right, region.Bottom));
        videoContext.VideoProcessorSetStreamDestRect(processor, 0, true, destination);
        videoContext.VideoProcessorSetStreamColorSpace1(processor, 0, ColorSpaceType.RgbFullG22NoneP709);
        videoContext.VideoProcessorSetOutputColorSpace1(processor, ColorSpaceType.YcbcrStudioG22LeftP709);
        videoContext.VideoProcessorSetStreamFrameFormat(processor, 0, VideoFrameFormat.Progressive);
    }

    private Rectangle SourceRegion(int width, int height)
    {
        var whole = new Rectangle(0, 0, width, height);
        if (crop is not { } c) return whole;
        var region = Rectangle.Intersect(whole, Rectangle.Round(c));
        return region.Width > 100 && region.Height > 60 ? region : whole;
    }

    private byte[]? Convert(ID3D11Texture2D frame)
    {
        if (source is null || processor is null || inputView is null || outputView is null) return null;
        context.CopySubresourceRegion(source, 0, 0, 0, 0, frame, 0, new Box(0, 0, 0, sourceSize.Width, sourceSize.Height, 1));
        var stream = new VideoProcessorStream { Enable = true, InputSurface = inputView };
        videoContext.VideoProcessorBlt(processor, outputView, 0, 1, [stream]);
        context.CopyResource(staging, output);
        var mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var bytes = new byte[Width * Height * 3 / 2];
            var pitch = (int)mapped.RowPitch;
            for (var row = 0; row < Height; row++)
                Marshal.Copy(mapped.DataPointer + row * pitch, bytes, row * Width, Width);
            var chroma = mapped.DataPointer + pitch * Height;
            for (var row = 0; row < Height / 2; row++)
                Marshal.Copy(chroma + row * pitch, bytes, Width * Height + row * Width, Width);
            return bytes;
        }
        finally
        {
            context.Unmap(staging, 0);
        }
    }

    private void ReleaseProcessor()
    {
        inputView?.Dispose();
        outputView?.Dispose();
        processor?.Dispose();
        enumerator?.Dispose();
        source?.Dispose();
        (inputView, outputView, processor, enumerator, source) = (null, null, null, null, null);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            session.Dispose();
            pool.Dispose();
            ReleaseProcessor();
            output.Dispose();
            staging.Dispose();
            videoContext.Dispose();
            videoDevice.Dispose();
            context.Dispose();
            device.Dispose();
        }
    }
}
