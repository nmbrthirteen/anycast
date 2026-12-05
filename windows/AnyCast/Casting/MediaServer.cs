using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AnyCast;

abstract record Content
{
    public sealed record FileContent(string Path, string Mime) : Content;
    public sealed record StreamContent(string Mime, bool Live, Func<IStreamProducer> Make) : Content;
}

sealed class MediaServer
{
    private readonly object gate = new();
    private TcpListener? listener;
    private Dictionary<string, Content> routes = [];
    private (IStreamProducer Producer, Socket Connection)? active;
    public int Port { get; private set; }

    public void Start()
    {
        lock (gate)
        {
            if (listener is not null) return;
            // Restarts keep the same port so URLs already handed to the TV stay valid.
            var next = new TcpListener(IPAddress.Any, Port);
            try { next.Start(); }
            catch (SocketException error) { throw new Failure($"AnyCast couldn't start its media server: {error.Message}"); }
            listener = next;
            Port = ((IPEndPoint)next.LocalEndpoint).Port;
            new Thread(() => AcceptLoop(next)) { IsBackground = true, Name = "media server" }.Start();
        }
    }

    private void AcceptLoop(TcpListener server)
    {
        while (true)
        {
            Socket connection;
            try { connection = server.AcceptSocket(); }
            catch (Exception error)
            {
                lock (gate) if (listener != server) return;
                Log.Write($"media server failed: {error.Message}, restarting");
                lock (gate) listener = null;
                Thread.Sleep(2000);
                try { Start(); } catch (Failure) { }
                return;
            }
            new Thread(() => Handle(connection)) { IsBackground = true, Name = "media request" }.Start();
        }
    }

    public Uri Publish(Content content, string ext, string host)
    {
        var ip = LocalAddress(host) ?? throw new Failure($"Your PC has no network route to the TV at {host}. Check both are on the same network, then try again.");
        var token = Guid.NewGuid().ToString("N")[..8];
        lock (gate) routes = new() { [$"/{token}.{ext}"] = content };
        return new Uri($"http://{ip}:{Port}/{token}.{ext}");
    }

    public void Clear()
    {
        (IStreamProducer, Socket)? previous;
        lock (gate)
        {
            routes = [];
            previous = active;
            active = null;
        }
        End(previous);
    }

    private void Handle(Socket connection)
    {
        connection.NoDelay = true;
        var head = ReadHead(connection);
        if (head is null)
        {
            connection.Dispose();
            return;
        }
        var lines = head.Split("\r\n");
        var parts = lines[0].Split(' ');
        if (parts.Length < 2)
        {
            connection.Dispose();
            return;
        }
        var method = parts[0];
        var path = parts[1].Split('?')[0];
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon]] = line[(colon + 1)..].Trim();
        }
        Content? content;
        lock (gate) routes.TryGetValue(path, out content);
        Log.Write($"tv requested {method} {path} range={headers.GetValueOrDefault("range", "-")} found={content is not null}");

        switch (content)
        {
            case Content.FileContent file: ServeFile(connection, file.Path, file.Mime, method, headers.GetValueOrDefault("range")); break;
            case Content.StreamContent stream: ServeStream(connection, stream.Mime, stream.Live, stream.Make); break;
            default: Send(connection, "404 Not Found", new() { ["Content-Length"] = "0" }, close: true); break;
        }
    }

    private static string? ReadHead(Socket connection)
    {
        var buffer = new List<byte>();
        var chunk = new byte[16384];
        connection.ReceiveTimeout = 10000;
        try
        {
            while (buffer.Count < 65536)
            {
                var read = connection.Receive(chunk);
                if (read <= 0) return null;
                buffer.AddRange(chunk.AsSpan(0, read));
                var text = Encoding.UTF8.GetString(buffer.ToArray());
                var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end >= 0) return text[..end];
            }
        }
        catch (SocketException) { }
        return null;
    }

    private void ServeFile(Socket connection, string path, string mime, string method, string? range)
    {
        FileStream file;
        try { file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20); }
        catch (Exception)
        {
            Send(connection, "404 Not Found", new() { ["Content-Length"] = "0" }, close: true);
            return;
        }
        using (file)
        {
            var size = file.Length;
            long start = 0, end = size - 1;
            var status = "200 OK";
            if (range is not null && range.StartsWith("bytes="))
            {
                var bounds = range[6..].Split('-');
                if (bounds.Length == 2)
                {
                    if (long.TryParse(bounds[0], out var first))
                    {
                        start = first;
                        if (long.TryParse(bounds[1], out var last)) end = Math.Min(last, size - 1);
                    }
                    else if (long.TryParse(bounds[1], out var suffix))
                    {
                        start = Math.Max(0, size - suffix);
                    }
                    status = "206 Partial Content";
                }
            }
            if (start > end)
            {
                Send(connection, "416 Range Not Satisfiable", new() { ["Content-Range"] = $"bytes */{size}", ["Content-Length"] = "0" }, close: true);
                return;
            }
            var headers = DlnaHeaders(mime, live: false);
            headers["Content-Length"] = (end - start + 1).ToString();
            headers["Accept-Ranges"] = "bytes";
            if (status.StartsWith("206")) headers["Content-Range"] = $"bytes {start}-{end}/{size}";
            if (method == "HEAD")
            {
                Send(connection, status, headers, close: true);
                return;
            }
            Send(connection, status, headers, close: false);
            file.Position = start;
            var buffer = new byte[1 << 20];
            var remaining = end - start + 1;
            try
            {
                while (remaining > 0)
                {
                    var read = file.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                    if (read <= 0) break;
                    SendAll(connection, buffer.AsSpan(0, read));
                    remaining -= read;
                }
            }
            catch (Exception) { }
            connection.Dispose();
        }
    }

    private void ServeStream(Socket connection, string mime, bool live, Func<IStreamProducer> make)
    {
        var headers = DlnaHeaders(mime, live: true);
        headers["Cache-Control"] = "no-cache";
        // MStar renderers stall after a bodiless HEAD on a live stream, so HEAD gets the stream too.
        var producer = make();
        (IStreamProducer, Socket)? previous;
        lock (gate)
        {
            previous = active;
            active = (producer, connection);
        }
        End(previous);

        Stream output;
        try { output = producer.Start(); }
        catch (Exception error)
        {
            Log.Write($"stream failed to start: {error.Message}");
            Send(connection, "500 Internal Server Error", new() { ["Content-Length"] = "0" }, close: true);
            return;
        }
        Send(connection, "200 OK", headers, close: false);

        // Live encoders must never wait on the TV, which reads in bursts, or capture backs up and audio drops out.
        var queue = new ChunkQueue();
        if (live)
        {
            new Thread(() =>
            {
                var buffer = new byte[64 * 1024];
                try
                {
                    int read;
                    while ((read = output.Read(buffer, 0, buffer.Length)) > 0 && queue.Push(buffer.AsSpan(0, read).ToArray())) { }
                }
                catch (Exception) { }
                queue.Finish();
            }) { IsBackground = true, Name = "stream reader" }.Start();
        }

        var failed = false;
        long sentBytes = 0;
        var windowStart = DateTime.UtcNow;
        var readBuffer = new byte[256 * 1024];
        while (!failed)
        {
            ReadOnlyMemory<byte> chunk;
            if (live)
            {
                if (queue.Pop() is not { } popped) break;
                chunk = popped;
            }
            else
            {
                int read;
                try { read = output.Read(readBuffer, 0, readBuffer.Length); } catch (Exception) { read = 0; }
                if (read <= 0) break;
                chunk = readBuffer.AsMemory(0, read);
            }
            sentBytes += chunk.Length;
            var elapsed = (DateTime.UtcNow - windowStart).TotalSeconds;
            if (elapsed >= 5)
            {
                Log.Write($"stream sent {sentBytes * 8 / elapsed / 1_000_000:0.0} Mbps, queued {queue.Bytes / 1024} KB");
                sentBytes = 0;
                windowStart = DateTime.UtcNow;
            }
            try { SendAll(connection, chunk.Span); } catch (Exception) { failed = true; }
        }
        Log.Write($"stream ended failed={failed}");
        queue.Finish();
        producer.Stop();
        connection.Dispose();
    }

    private static void SendAll(Socket connection, ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            var sent = connection.Send(data);
            if (sent <= 0) throw new IOException("connection closed");
            data = data[sent..];
        }
    }

    // A TV that stops reading leaves the send thread blocked forever; closing the connection releases it.
    private static void End((IStreamProducer Producer, Socket Connection)? stream)
    {
        if (stream is not { } s) return;
        try { s.Connection.Close(); } catch (Exception) { }
        s.Producer.Stop();
    }

    private static Dictionary<string, string> DlnaHeaders(string mime, bool live) => new()
    {
        ["Content-Type"] = mime,
        ["transferMode.dlna.org"] = mime.StartsWith("image/") ? "Interactive" : "Streaming",
        ["contentFeatures.dlna.org"] = DLNAClient.ProtocolInfo(mime, live).Split(':').Last(),
        ["Server"] = "AnyCast/1.0 UPnP/1.0 DLNADOC/1.50",
    };

    private static void Send(Socket connection, string status, Dictionary<string, string> headers, bool close)
    {
        var head = new StringBuilder($"HTTP/1.1 {status}\r\n");
        foreach (var (key, value) in headers) head.Append($"{key}: {value}\r\n");
        head.Append("Connection: close\r\n\r\n");
        try { SendAll(connection, Encoding.UTF8.GetBytes(head.ToString())); } catch (Exception) { }
        if (close) connection.Dispose();
    }

    public static string? LocalAddress(string host)
    {
        if (!IPAddress.TryParse(host, out var remote))
        {
            try { remote = Dns.GetHostAddresses(host).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork); }
            catch (SocketException) { return null; }
            if (remote is null) return null;
        }
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(remote, 9);
            return ((IPEndPoint)socket.LocalEndPoint!).Address.ToString();
        }
        catch (SocketException) { return null; }
    }
}

sealed class ChunkQueue
{
    private const int Limit = 64 << 20;
    private readonly LinkedList<byte[]> chunks = new();
    private bool finished;
    public int Bytes { get; private set; }

    // When the TV falls far behind, the oldest video is dropped so it catches up to live.
    // The skipped amount stays a multiple of 188 bytes so the TV stays aligned to MPEG-TS packets.
    public bool Push(byte[] chunk)
    {
        lock (chunks)
        {
            if (finished) return false;
            chunks.AddLast(chunk);
            Bytes += chunk.Length;
            if (Bytes > Limit)
            {
                var dropped = 0;
                while (Bytes > Limit / 2 && chunks.Count > 1)
                {
                    dropped += chunks.First!.Value.Length;
                    Bytes -= chunks.First.Value.Length;
                    chunks.RemoveFirst();
                }
                var extra = (188 - dropped % 188) % 188;
                while (extra > 0 && chunks.Count > 0)
                {
                    var first = chunks.First!.Value;
                    var cut = Math.Min(extra, first.Length);
                    chunks.First.Value = first[cut..];
                    Bytes -= cut;
                    extra -= cut;
                    if (chunks.First.Value.Length == 0) chunks.RemoveFirst();
                }
                Log.Write($"stream: tv fell behind, skipped {dropped / 1024} KB to catch up");
            }
            Monitor.Pulse(chunks);
            return true;
        }
    }

    public byte[]? Pop()
    {
        lock (chunks)
        {
            while (chunks.Count == 0 && !finished) Monitor.Wait(chunks);
            if (chunks.Count == 0) return null;
            using var merged = new MemoryStream();
            while (merged.Length < 256 * 1024 && chunks.Count > 0)
            {
                var next = chunks.First!.Value;
                chunks.RemoveFirst();
                Bytes -= next.Length;
                merged.Write(next);
            }
            return merged.ToArray();
        }
    }

    public void Finish()
    {
        lock (chunks)
        {
            finished = true;
            Monitor.PulseAll(chunks);
        }
    }
}
