using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace AnyCast;

static class SSDP
{
    private static readonly string[] SearchTargets =
    [
        "urn:schemas-upnp-org:device:MediaRenderer:1",
        "urn:schemas-upnp-org:service:AVTransport:1",
    ];

    private static readonly IPEndPoint Group = new(IPAddress.Parse("239.255.255.250"), 1900);

    // Windows sends multicast out of one adapter only, which is often a VPN or Hyper-V switch, so every IPv4 adapter searches.
    public static async Task<List<Uri>> Search(double timeout = 4)
    {
        var sockets = LocalAddresses().Select(address =>
        {
            var socket = new UdpClient(new IPEndPoint(address, 0));
            socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 4);
            return socket;
        }).ToList();
        var locations = new List<Uri>();
        var deadline = DateTime.UtcNow.AddSeconds(timeout);
        try
        {
            var receivers = sockets.Select(socket => Receive(socket, locations, deadline)).ToList();
            while (DateTime.UtcNow < deadline)
            {
                foreach (var socket in sockets)
                {
                    foreach (var target in SearchTargets)
                    {
                        var message = Encoding.UTF8.GetBytes($"M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: {target}\r\n\r\n");
                        try { await socket.SendAsync(message, Group); } catch (SocketException) { }
                    }
                }
                await Task.Delay(1200);
            }
            await Task.WhenAll(receivers);
        }
        finally
        {
            sockets.ForEach(s => s.Dispose());
        }
        lock (locations) return [.. locations];
    }

    private static async Task Receive(UdpClient socket, List<Uri> locations, DateTime deadline)
    {
        while (true)
        {
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return;
            using var cancel = new CancellationTokenSource(left);
            UdpReceiveResult result;
            try { result = await socket.ReceiveAsync(cancel.Token); }
            catch (Exception) { return; }
            var text = Encoding.UTF8.GetString(result.Buffer);
            if (Header("location", text) is { } location && Uri.TryCreate(location, UriKind.Absolute, out var url))
            {
                lock (locations) if (!locations.Contains(url)) locations.Add(url);
            }
        }
    }

    private static IEnumerable<IPAddress> LocalAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback && n.SupportsMulticast)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254."));

    private static string? Header(string name, string response)
    {
        foreach (var line in response.Split("\r\n"))
        {
            var colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) return line[(colon + 1)..].Trim();
        }
        return null;
    }
}

static class TVDiscovery
{
    private const string KnownKey = "knownTVs";

    private static List<Uri> Known() =>
        Store.Get(KnownKey, "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => Uri.TryCreate(s, UriKind.Absolute, out var u) ? u : null).OfType<Uri>().ToList();

    // Some TVs only answer multicast searches intermittently, so the last description URLs are retried directly.
    public static async Task<List<Renderer>> Find()
    {
        var locations = await SSDP.Search();
        locations.AddRange(Known().Where(k => !locations.Contains(k)));
        var loaded = await Task.WhenAll(locations.Select(async location =>
        {
            try { return await DeviceDescription.Load(location); } catch (Exception) { return null; }
        }));
        var found = new List<Renderer>();
        foreach (var renderer in loaded.OfType<Renderer>())
        {
            if (!found.Any(f => f.AVTransport == renderer.AVTransport)) found.Add(renderer);
        }
        if (found.Count > 0) Store.Set(KnownKey, string.Join(' ', found.Select(f => f.Id)));
        return [.. found.OrderBy(f => f.Name)];
    }

    // A refused connection means the TV is on the network but its casting service has stopped, which a power cycle fixes.
    public static async Task<bool> KnownTVIsStuck()
    {
        foreach (var url in Known())
        {
            using var client = new TcpClient();
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await client.ConnectAsync(url.Host, url.Port, cancel.Token); }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionRefused) { return true; }
            catch (Exception) { }
        }
        return false;
    }
}
