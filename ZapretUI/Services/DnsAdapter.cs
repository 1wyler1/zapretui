using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace ZapretUI.Services;

internal sealed record DnsProvider(string Id, string Name, string Udp, string HttpsIp, string Template)
{
    internal bool Custom => Template.Length == 0;
    internal bool UseHttps(bool encrypted) => encrypted && !Custom;
    internal string Address(bool encrypted) => UseHttps(encrypted) ? HttpsIp : Udp;
}

internal static class DnsCatalog
{
    internal static IReadOnlyList<DnsProvider> All { get; } = Array.AsReadOnly<DnsProvider>(
    [
        new("cloudflare", "Cloudflare", "1.0.0.1", "1.1.1.1", "https://1.1.1.1/dns-query"),
        new("google", "Google", "8.8.4.4", "8.8.8.8", "https://dns.google/dns-query"),
        new("quad9", "Quad9", "9.9.9.9", "9.9.9.9", "https://dns.quad9.net/dns-query"),
        new("yandex", "Yandex DNS", "77.88.8.8", "77.88.8.8", "https://common.dot.dns.yandex.net/dns-query")
    ]);

    // The UI and the service validate independently. Never accept a URL, port,
    // host name, list, alternate numeric notation or a custom DoH template here.
    internal static DnsProvider? Custom(string? value)
    {
        if (value is not { Length: >= 7 and <= 15 } ||
            !IPAddress.TryParse(value, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            !string.Equals(ip.ToString(), value, StringComparison.Ordinal)) return null;
        var bytes = ip.GetAddressBytes();
        if (bytes is [0 or 127 or >= 224, ..] or [169, 254, ..] or [198, 18 or 19, ..] or
            [192, 0, 0 or 2, ..] or [198, 51, 100, ..] or [203, 0, 113, ..]) return null;
        return new("ip:" + value, "Custom DNS", value, value, "");
    }

    internal static DnsProvider? Find(string? id) =>
        id != null && id.StartsWith("ip:", StringComparison.Ordinal)
            ? Custom(id[3..]) : All.FirstOrDefault(p => p.Id == id);
}

// Both ends of the pipe independently select the interface. The caller cannot
// nominate a different NIC or supply a command line, template or file path.
internal static class DnsAdapter
{
    internal static bool Supported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041);
    internal static bool Encrypted => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
    [DllImport("iphlpapi.dll")]
    private static extern uint GetBestInterface(uint destination, out uint index);

    internal static Guid Current() => Current(DnsCatalog.All[0]);

    internal static Guid Current(DnsProvider provider)
    {
        if (!Supported) return Guid.Empty;
        try
        {
            static uint Route(string ip) =>
                GetBestInterface(BitConverter.ToUInt32(IPAddress.Parse(ip).GetAddressBytes()), out uint index) == 0
                    ? index : 0;
            uint selected = Route(provider.Address(Encrypted));
            if (selected == 0 || selected != Route("1.1.1.1") || selected != Route("8.8.8.8")) return Guid.Empty;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211) ||
                    !nic.Supports(NetworkInterfaceComponent.IPv4)) continue;
                var config = nic.GetIPProperties();
                if (config.GetIPv4Properties().Index != selected ||
                    !config.GatewayAddresses.Any(g => g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork))
                    continue;
                return Guid.TryParse(nic.Id, out var id) ? id : Guid.Empty;
            }
        }
        catch (NetworkInformationException) { }
        return Guid.Empty;
    }
}
