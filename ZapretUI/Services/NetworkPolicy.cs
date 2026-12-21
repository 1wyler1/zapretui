using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace ZapretUI.Services;

internal static class NetworkPolicy
{
    internal static bool Public(IPAddress ip) =>
        VideoRelay.PublicAddress(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);

    internal static bool PublicHost(string host) =>
        IPAddress.TryParse(host, out var ip) ? Public(ip) :
        Uri.CheckHostName(host) == UriHostNameType.Dns && host.TrimEnd('.').Contains('.') &&
        !host.TrimEnd('.').EndsWith(".local", StringComparison.OrdinalIgnoreCase) &&
        !host.TrimEnd('.').EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);

    private static async Task<IPAddress[]> Resolve(string host,CancellationToken ct)
    {
        if (PublicHost(host))
        {
            var ips = await Dns.GetHostAddressesAsync(host,ct).ConfigureAwait(false);
            var filtered = ips.Where(Public).ToArray();
            if (filtered.Length > 0) return filtered;
        }
        throw new IOException(UiText.English ? "A public endpoint is required." : "Необходим публичный адрес сервера.");
    }

    internal static async ValueTask<Stream> Connect(SocketsHttpConnectionContext context,CancellationToken ct)
    {
        var ep = context.DnsEndPoint;
        var ips = await Resolve(ep.Host,ct).ConfigureAwait(false);
        var socket = new Socket(SocketType.Stream,ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(ips,ep.Port,ct).ConfigureAwait(false);
            return new NetworkStream(socket,true);
        }
        catch { socket.Dispose(); throw; }
    }

    // Resolve once and pass only the approved IP to Xray. Keep the original TLS name.
    internal static async Task<string> PinEndpoints(string json,bool subscription,CancellationToken ct)
    {
        if (!subscription && !json.Contains("\"downloadSettings\"",StringComparison.Ordinal)) return json;
        var root = JsonNode.Parse(json)!;
        var outbound = root["outbounds"]![1]!;
        async Task Pin(JsonNode endpoint)
        {
            string host = endpoint["address"]!.GetValue<string>();
            var ips = await Resolve(host,ct).ConfigureAwait(false);
            endpoint["address"] = ips.OrderBy(ip => ip.AddressFamily != AddressFamily.InterNetwork).First().ToString();
        }
        if (subscription)
        {
            var settings = outbound["settings"]!;
            await Pin((settings["vnext"] ?? settings["servers"])![0]!);
        }
        if (outbound["streamSettings"]?["xhttpSettings"]?["extra"]?["downloadSettings"] is JsonNode download &&
            download["address"] != null) await Pin(download);
        return root.ToJsonString();
    }
}
