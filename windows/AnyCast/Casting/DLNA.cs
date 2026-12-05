using System.Globalization;
using System.Net.Http;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AnyCast;

sealed record Renderer(string Id, string Name, string Model, string Host, Uri AVTransport, Uri? RenderingControl);

sealed class UPnPError(int code, string detail) : Exception($"TV error {code}: {detail}")
{
    public int Code { get; } = code;
}

static class DeviceDescription
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(4) };

    public static async Task<Renderer?> Load(Uri location)
    {
        var xml = XDocument.Parse(await Http.GetStringAsync(location));
        string? First(string name) => xml.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();
        var baseUrl = First("URLBase") is { Length: > 0 } b && Uri.TryCreate(b, UriKind.Absolute, out var u) ? u : location;
        Uri? Resolve(string? path) => path is null ? null : Uri.TryCreate(baseUrl, path, out var r) ? r : null;

        var services = xml.Descendants().Where(e => e.Name.LocalName == "service")
            .Select(s => (type: s.Elements().FirstOrDefault(e => e.Name.LocalName == "serviceType")?.Value.Trim() ?? "",
                          control: s.Elements().FirstOrDefault(e => e.Name.LocalName == "controlURL")?.Value.Trim()))
            .ToList();
        var transport = services.FirstOrDefault(s => s.type.Contains(":AVTransport:"));
        if (Resolve(transport.control) is not { } transportUrl) return null;
        var rendering = services.FirstOrDefault(s => s.type.Contains(":RenderingControl:"));

        return new Renderer(
            location.AbsoluteUri,
            First("friendlyName") ?? location.Host,
            string.Join(' ', new[] { First("manufacturer"), First("modelName") }.OfType<string>()),
            location.Host,
            transportUrl,
            Resolve(rendering.control));
    }
}

enum MediaKind { Video, Audio, Image }

sealed record MediaItem(Uri Url, string Title, string Mime, MediaKind Kind, bool IsLive);

sealed class DLNAClient(Renderer renderer)
{
    private const string Transport = "urn:schemas-upnp-org:service:AVTransport:1";
    private const string Rendering = "urn:schemas-upnp-org:service:RenderingControl:1";
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    public Renderer Renderer => renderer;

    public async Task Load(MediaItem item, CancellationToken cancel)
    {
        var started = DateTime.UtcNow;
        try { await Call(Transport, "Stop"); } catch (Exception) { }
        var stopped = DateTime.UtcNow;
        try
        {
            await SetURIWhenAllowed(item, item.Mime, cancel);
        }
        catch (UPnPError error) when (item.Mime == "video/mpeg" && error.Code != 606)
        {
            await SetURIWhenAllowed(item, "video/mp2t", cancel);
        }
        Log.Write($"tv took {(stopped - started).TotalSeconds:0.0}s to stop, {(DateTime.UtcNow - stopped).TotalSeconds:0.0}s to accept the stream");
        Exception? lastError = null;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                await Play();
                return;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                lastError = error;
                Log.Write($"play failed: {error.Message}, retrying");
                await Task.Delay(800, cancel);
            }
        }
        if (lastError is not null) throw lastError;
    }

    public Task Play() => Call(Transport, "Play", ("Speed", "1"));
    public Task Pause() => Call(Transport, "Pause");
    public Task Stop() => Call(Transport, "Stop");
    public Task Seek(double seconds) => Call(Transport, "Seek", ("Unit", "REL_TIME"), ("Target", Format(seconds)));

    public async Task<string> TransportState() => Value("CurrentTransportState", await Call(Transport, "GetTransportInfo")) ?? "UNKNOWN";

    public async Task<(double Position, double Duration)> Position()
    {
        var xml = await Call(Transport, "GetPositionInfo");
        return (ParseTime(Value("RelTime", xml)), ParseTime(Value("TrackDuration", xml)));
    }

    public async Task<int> Volume()
    {
        if (renderer.RenderingControl is null) return 0;
        return int.TryParse(Value("CurrentVolume", await Call(Rendering, "GetVolume", ("Channel", "Master"))), out var v) ? v : 0;
    }

    public Task SetVolume(int volume) =>
        renderer.RenderingControl is null ? Task.CompletedTask : Call(Rendering, "SetVolume", ("Channel", "Master"), ("DesiredVolume", volume.ToString()));

    // Right after waking up, the TV refuses new media with 606 for several seconds.
    private async Task SetURIWhenAllowed(MediaItem item, string mime, CancellationToken cancel)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                await SetURI(item, mime);
                return;
            }
            catch (UPnPError error) when (error.Code == 606)
            {
                Log.Write("tv refused new media (606), retrying");
                await Task.Delay(1500, cancel);
            }
        }
        await SetURI(item, mime);
    }

    private Task SetURI(MediaItem item, string mime) =>
        Call(Transport, "SetAVTransportURI", ("CurrentURI", item.Url.AbsoluteUri), ("CurrentURIMetaData", Didl(item, mime)));

    private async Task<string> Call(string service, string action, params (string Name, string Value)[] arguments)
    {
        var endpoint = service == Rendering ? renderer.RenderingControl : renderer.AVTransport;
        if (endpoint is null) return "";
        var args = string.Concat(new[] { ("InstanceID", "0") }.Concat(arguments).Select(a => $"<{a.Item1}>{Escape(a.Item2)}</{a.Item1}>"));
        var body = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
            $"<s:Body><u:{action} xmlns:u=\"{service}\">{args}</u:{action}></s:Body></s:Envelope>";
        // Status reads should fail fast when the TV is off; SetAVTransportURI can take long while the TV probes the stream.
        var timeout = action == "SetAVTransportURI" ? 30 : action.StartsWith("Get") ? 5 : 10;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(body, Encoding.UTF8) };
        request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("text/xml; charset=\"utf-8\"");
        request.Headers.TryAddWithoutValidation("SOAPACTION", $"\"{service}#{action}\"");
        using var response = await Http.SendAsync(request, cancel.Token);
        var xml = await response.Content.ReadAsStringAsync(cancel.Token);
        if ((int)response.StatusCode >= 300)
        {
            throw new UPnPError(int.TryParse(Value("errorCode", xml), out var code) ? code : (int)response.StatusCode,
                Value("errorDescription", xml) ?? $"{action} failed");
        }
        return xml;
    }

    public static string ProtocolInfo(string mime, bool live)
    {
        var flags = live ? "DLNA.ORG_OP=00;DLNA.ORG_CI=1;DLNA.ORG_FLAGS=01700000000000000000000000000000"
                         : "DLNA.ORG_OP=01;DLNA.ORG_CI=0;DLNA.ORG_FLAGS=01700000000000000000000000000000";
        return $"http-get:*:{mime}:{flags}";
    }

    private static string Didl(MediaItem item, string mime)
    {
        var upnpClass = item.Kind switch
        {
            MediaKind.Video => "object.item.videoItem",
            MediaKind.Audio => "object.item.audioItem.musicTrack",
            _ => "object.item.imageItem.photo",
        };
        return "<DIDL-Lite xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\">" +
            $"<item id=\"0\" parentID=\"-1\" restricted=\"1\"><dc:title>{Escape(item.Title)}</dc:title><upnp:class>{upnpClass}</upnp:class>" +
            $"<res protocolInfo=\"{ProtocolInfo(mime, item.IsLive)}\">{Escape(item.Url.AbsoluteUri)}</res></item></DIDL-Lite>";
    }

    private static string Escape(string text) => SecurityElement.Escape(text) ?? "";

    private static string? Value(string tag, string xml)
    {
        var match = Regex.Match(xml, $@"<(?:\w+:)?{tag}[^>]*>(.*?)</(?:\w+:)?{tag}>", RegexOptions.Singleline);
        return match.Success ? match.Groups[1].Value : null;
    }

    public static string Format(double seconds)
    {
        var total = Math.Max(0, (int)seconds);
        return $"{total / 3600}:{total / 60 % 60:00}:{total % 60:00}";
    }

    private static double ParseTime(string? time)
    {
        if (time is null || time.Contains("NOT_IMPLEMENTED")) return 0;
        return time.Split('.')[0].Split(':')
            .Select(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0)
            .Aggregate(0.0, (sum, part) => sum * 60 + part);
    }
}
