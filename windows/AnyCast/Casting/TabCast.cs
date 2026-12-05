using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AnyCast;

sealed class TabCastServer
{
    public const int Port = 47801;
    // Derived from the "key" in Extension/manifest.json, so every unpacked install gets this ID.
    public const string ExtensionOrigin = "chrome-extension://khjccglcnoeigpocpbmeeajnmjjplinl";
    public event Action<TabSession>? Session;

    // The port can still be held right after a relaunch, so keep trying instead of leaving the extension without a server.
    public void Start() => new Thread(Run) { IsBackground = true, Name = "tab cast server" }.Start();

    private void Run()
    {
        while (true)
        {
            var listener = new TcpListener(IPAddress.Loopback, Port);
            try
            {
                listener.Start();
                while (true)
                {
                    var client = listener.AcceptTcpClient();
                    _ = Task.Run(() => Accept(client));
                }
            }
            catch (SocketException error)
            {
                Log.Write($"tab cast server failed: {error.Message}, retrying");
                listener.Stop();
                Thread.Sleep(3000);
            }
        }
    }

    private async Task Accept(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        var head = await ReadHead(stream);
        if (head is null) return;
        var headers = head.Split("\r\n").Skip(1)
            .Select(line => line.Split(':', 2))
            .Where(parts => parts.Length == 2)
            .GroupBy(parts => parts[0].Trim().ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.First()[1].Trim());
        // Any web page or other extension can reach localhost, so only the AnyCast extension may send a stream.
        if (headers.GetValueOrDefault("origin") != ExtensionOrigin || !headers.TryGetValue("sec-websocket-key", out var key))
        {
            await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
            return;
        }
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));
        using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.FromSeconds(20) });
        await Receive(socket);
    }

    private async Task Receive(WebSocket socket)
    {
        TabSession? session = null;
        var buffer = new byte[1 << 20];
        var message = new MemoryStream();
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                var data = message.ToArray();
                message.SetLength(0);
                if (data.Length == 0) continue;
                if (result.MessageType == WebSocketMessageType.Text && session is null)
                {
                    var info = JsonSerializer.Deserialize<Dictionary<string, string>>(data) ?? [];
                    var started = new TabSession(info.GetValueOrDefault("title", "Browser tab"), info.GetValueOrDefault("mimeType", ""),
                        () => socket.Abort());
                    try { started.Start(); }
                    catch (Exception error)
                    {
                        Log.Write($"tab cast failed to start: {error.Message}");
                        return;
                    }
                    session = started;
                    Log.Write($"tab cast started: {started.Title} {started.MimeType}");
                    Session?.Invoke(started);
                }
                else if (result.MessageType == WebSocketMessageType.Binary)
                {
                    session?.Write(data);
                }
            }
        }
        catch (Exception) { }
        session?.Close();
    }

    private static async Task<string?> ReadHead(NetworkStream stream)
    {
        var buffer = new List<byte>();
        var one = new byte[1];
        while (buffer.Count < 16384)
        {
            if (await stream.ReadAsync(one) <= 0) return null;
            buffer.Add(one[0]);
            if (buffer.Count >= 4 && buffer[^1] == '\n' && buffer[^2] == '\r' && buffer[^3] == '\n' && buffer[^4] == '\r')
                return Encoding.ASCII.GetString(buffer.ToArray());
        }
        return null;
    }
}

sealed class TabSession(string title, string mimeType, Action disconnect)
{
    public string Title => title;
    public string MimeType => mimeType;
    public event Action? Ended;
    private readonly object gate = new();
    private Process? process;
    private Stream? input;
    private Stream? consumer;
    private bool closed;

    public void Start()
    {
        var ffmpeg = Tools.FFmpeg ?? throw new Failure("ffmpeg not found");
        string[] video = mimeType.Contains("h264") ? ["-c:v", "copy"] : Encoders.Live(12_000_000, 30);
        var info = Tools.StartInfo(ffmpeg, ["-hide_banner", "-loglevel", "warning", "-fflags", "+genpts+nobuffer", "-i", "pipe:0",
            "-map", "0:v:0", "-map", "0:a:0?", .. video,
            "-c:a", "aac", "-b:a", "256k", "-ar", "48000",
            "-f", "mpegts", "-muxrate", "20000000", "-pcr_period", "20",
            "-flush_packets", "1", "-muxdelay", "0", "-muxpreload", "0", "pipe:1"]);
        info.RedirectStandardInput = true;
        process = Process.Start(info) ?? throw new Failure("ffmpeg did not start");
        ChildProcesses.Adopt(process);
        input = process.StandardInput.BaseStream;
        var log = Log.FFmpegStream();
        _ = process.StandardError.BaseStream.CopyToAsync(log).ContinueWith(_ => log.Dispose());
        var output = process.StandardOutput.BaseStream;

        new Thread(() =>
        {
            var buffer = new byte[64 * 1024];
            int read;
            try
            {
                // Writes hold the lock so a consumer is never disposed mid-write.
                while ((read = output.Read(buffer, 0, buffer.Length)) > 0)
                {
                    lock (gate)
                    {
                        if (consumer is null) continue;
                        try { consumer.Write(buffer, 0, read); }
                        catch (Exception)
                        {
                            consumer.Dispose();
                            consumer = null;
                        }
                    }
                }
            }
            catch (Exception) { }
            Close();
        }) { IsBackground = true, Name = "tab cast output" }.Start();
    }

    public void Write(byte[] data)
    {
        try { input?.Write(data); input?.Flush(); }
        catch (Exception) { Close(); }
    }

    public void SetConsumer(Stream? stream)
    {
        lock (gate)
        {
            if (consumer != stream) consumer?.Dispose();
            consumer = stream;
        }
    }

    public void Release(Stream stream)
    {
        lock (gate)
        {
            if (consumer == stream) consumer = null;
            stream.Dispose();
        }
    }

    public IStreamProducer MakeProducer() => new TabProducer(this);

    public void Close()
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
        }
        try { input?.Dispose(); } catch (Exception) { }
        if (process is not null) Tools.End(process);
        SetConsumer(null);
        disconnect();
        Log.Write($"tab cast ended: {title}");
        Ended?.Invoke();
    }
}

// Each TV request gets a fresh pipe fed from the one running encoder; MPEG-TS can be joined mid-stream.
sealed class TabProducer(TabSession session) : IStreamProducer
{
    private AnonymousPipeServerStream? writer;
    private AnonymousPipeClientStream? reader;

    public Stream Start()
    {
        writer = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None, 1 << 20);
        reader = new AnonymousPipeClientStream(PipeDirection.In, writer.ClientSafePipeHandle);
        session.SetConsumer(writer);
        return reader;
    }

    // Closing the read end first fails a write blocked on a full pipe, which would otherwise hold the session lock.
    public void Stop()
    {
        reader?.Dispose();
        if (writer is not null) session.Release(writer);
    }
}
