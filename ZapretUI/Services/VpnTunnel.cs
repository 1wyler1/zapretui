using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ZapretUI.Services;

// This is the entire router-specific IPC surface. No raw Xray JSON, arbitrary routes,
// credentials from the subscription, file names to launch or scripts cross it.
internal sealed record TunnelRequest(bool Full, string[] Apps, int Port, Guid LocalId);

internal static class VpnTunnel
{
    internal const int MaxApps = 32;
    internal const string Name = "ZapretUI VPN";
    internal const string Gateway = "198.18.47.1";
    internal const string Inbound = "zapretui-tun";
    internal const string AppInbound = "zapretui-apps";
    internal const string AppBinary = "ZapretUI.AppRouter.exe";
    internal const string AppLaunch = "APP_ROUTER_START";
    internal const string Busy = "TUN_BUSY", Routes = "TUN_ROUTES", Stopped = "TUN_STOPPED",
        Integrity = "TUN_INTEGRITY", Bridge = "TUN_BRIDGE", Launch = "TUN_LAUNCH";

    internal static bool ValidApp(string? path)
    {
        if (path is not {Length: >= 8 and <= 512} || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] != '\\' || !path.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) ||
            path[2..].IndexOfAny(['/',':','*','?','"','<','>','|']) >= 0 || path.Any(char.IsControl))
            return false;
        var parts = path[3..].Split('\\');
        return parts[^1].Length > 4 && parts.All(p => p.Length is > 0 and <= 255 &&
            !p.EndsWith(' ') && !p.EndsWith('.')) &&
            !new[]{"xray.exe","ZapretUI.Service.exe","ZapretUI.exe","winws2.exe",AppBinary}
                .Contains(parts[^1], StringComparer.OrdinalIgnoreCase);
    }

    internal static string[] LoadApps(string[]? saved) => (saved ?? [])
        .Where(ValidApp).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxApps).ToArray();

    internal static void Validate(TunnelRequest? request)
    {
        if (request is not { Apps: { Length: <= MaxApps }, Port: >= 1024 and <= 65535 } ||
            request.LocalId == Guid.Empty || request.Full != (request.Apps.Length==0) ||
            request.Apps.Any(p=>!ValidApp(p)) ||
            request.Apps.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=request.Apps.Length)
            throw new InvalidDataException();
    }

    // The local router receives no subscription credentials. Only Full installs routes.
    internal static string WithBridge(string json,TunnelRequest request,string? adapter)
    {
        Validate(request);
        var root=JsonNode.Parse(json)!;
        if(!request.Full)
        {
            root["inbounds"]!.AsArray().Add(JsonSerializer.SerializeToNode(new {
                listen="127.0.0.1",port=request.Port,protocol="socks",tag=AppInbound,
                settings=new { auth="password", ip="127.0.0.1", udp=true,
                    users=new[]{new {user="zui",pass=request.LocalId.ToString("N")}} }
            }));
            root["routing"]!["rules"]!.AsArray().Insert(0,JsonSerializer.SerializeToNode(
                new {type="field",inboundTag=new[]{AppInbound},outboundTag="vpn"}));
            return root.ToJsonString();
        }
        PinTransport(root,adapter);
        root["inbounds"]!.AsArray().Add(JsonSerializer.SerializeToNode(new {
            listen="127.0.0.1",port=request.Port,protocol="vless",tag=Inbound,
            settings=new {clients=new[]{new{id=request.LocalId}},decryption="none"}
        }));
        root["routing"]!["rules"]!.AsArray().Insert(0,JsonSerializer.SerializeToNode(
            new {type="field",inboundTag=new[]{Inbound},outboundTag="vpn"}));
        return root.ToJsonString();
    }

    internal static string PinTransport(string json, string adapter)
    {
        var root=JsonNode.Parse(json)!;
        PinTransport(root,adapter);
        return root.ToJsonString();
    }

    private static void PinTransport(JsonNode root,string? adapter)
    {
        if(string.IsNullOrWhiteSpace(adapter) || adapter.Equals(Name,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        var outbound=root["outbounds"]![1]!;
        static void Bind(JsonNode stream,string name)
        {
            stream["sockopt"] ??= new JsonObject();
            stream["sockopt"]!["interface"]=name;
        }
        outbound["streamSettings"] ??= new JsonObject();
        var stream=outbound["streamSettings"]!;
        Bind(stream,adapter);
        if(stream["xhttpSettings"]?["extra"]?["downloadSettings"] is JsonNode download)
            Bind(download,adapter);
    }

    // Called only by the service with a verified client image. Paths in process
    // matchers are data, never opened or started by the privileged process.
    internal static string Router(TunnelRequest request,string clientXray)
    {
        Validate(request);
        if (!request.Full) throw new InvalidDataException("A selective profile cannot create a TUN.");
        var settings = new Dictionary<string,object> {
            ["name"]=Name, ["mtu"]=1400,
            ["gateway"]=new[]{Gateway+"/30","fd63:7a75:6900::1/126"},
            ["autoSystemRoutingTable"]=new[]{"0.0.0.0/1","128.0.0.0/1","::/1","8000::/1"},
            ["autoOutboundsInterface"]="auto",
            ["dns"]=new[]{"1.1.1.1","9.9.9.9"},
            ["autoSystemWfpBlockLeak"]=new[]{"dns"}
        };
        var rules=new List<object> {
            new { type="field",process=new[]{"self/",clientXray.Replace('\\','/')},outboundTag="direct" },
            new { type="field",ip=new[]{"127.0.0.0/8","::1/128","169.254.0.0/16","fe80::/10",
                "224.0.0.0/4","ff00::/8","255.255.255.255/32"},outboundTag="direct" }
        };
        rules.Add(new {type="field",network="tcp,udp",outboundTag="bridge"});
        return JsonSerializer.Serialize(new {
            log=new{loglevel="error"},
            inbounds=new[]{new{protocol="tun",tag="adapter",settings}},
            outbounds=new object[]{
                new{protocol="blackhole",tag="deny"},
                new{protocol="freedom",tag="direct"},
                new{protocol="vless",tag="bridge",settings=new{vnext=new[]{new {
                    address="127.0.0.1",port=request.Port,users=new[]{new{id=request.LocalId,encryption="none"}}
                }}}}
            },
            routing=new{domainStrategy="AsIs",rules}
        });
    }

    internal static NetworkInterface? Physical()
    {
        var id=DnsAdapter.Current();
        if(id==Guid.Empty) return null;
        return NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n=>
            Guid.TryParse(n.Id,out var candidate) && id==candidate && n.Name!=Name);
    }

    // Wintun devices and the two default routes can outlive their owner for
    // different amounts of time. Never delete an interface or a route by name.
    // GetAdaptersAddresses can re-list a removed Wintun interface by name
    // long after PnP removal. A live or partially configured NIC still blocks us.
    internal static bool IsRetired(string description, OperationalStatus status, bool v4, bool v6, int addresses) =>
        status is OperationalStatus.Down or OperationalStatus.NotPresent &&
        !v4 && !v6 && addresses == 0 && description.Contains("Wintun", StringComparison.OrdinalIgnoreCase);

    internal static int? DeviceIndex()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!nic.Name.Equals(Name, StringComparison.OrdinalIgnoreCase)) continue;
                var props = nic.GetIPProperties();
                bool v4 = nic.Supports(NetworkInterfaceComponent.IPv4);
                if (IsRetired(nic.Description, nic.OperationalStatus, v4,
                    nic.Supports(NetworkInterfaceComponent.IPv6), props.UnicastAddresses.Count)) continue;
                return v4 ? props.GetIPv4Properties().Index : 0;
            }
            return null;
        }
        catch (NetworkInformationException) { return 0; }
    }

    internal static bool Released(int? previous, int? current, uint first, uint second) =>
        current == null && (previous is not > 0 || (first != previous && second != previous));

    internal static Task<bool> WaitForReleaseAsync(int? previous, CancellationToken ct) =>
        WaitUntilAsync(() => Released(previous, DeviceIndex(), DnsAdapter.Route("1.1.1.1"),
            DnsAdapter.Route("208.67.222.222")), 50, 100, ct);

    internal static async Task<bool> WaitUntilAsync(Func<bool> ready, int retries, int delayMs, CancellationToken ct)
    {
        for (int i = 0; ; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (ready()) return true;
            if (i >= retries) return false;
            await Task.Delay(delayMs, ct).ConfigureAwait(false);
        }
    }

    internal static async Task<NetworkInterface?> WaitForPhysicalAsync(CancellationToken ct)
    {
        NetworkInterface? nic = null;
        await WaitUntilAsync(() =>
        {
            try { return (nic = Physical()) != null; }
            catch (NetworkInformationException) { return false; }
        }, 20, 100, ct).ConfigureAwait(false);
        return nic;
    }

    internal static bool Ready()
    {
        try
        {
            var adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
                n.Name == Name && n.OperationalStatus == OperationalStatus.Up && n.Supports(NetworkInterfaceComponent.IPv4));
            if (adapter == null) return false;
            var properties = adapter.GetIPProperties();
            int index = properties.GetIPv4Properties().Index;
            // Windows can expose the interface before either half of the two /1 routes is installed.
            return index > 0 && properties.UnicastAddresses.Any(ip => ip.Address.Equals(IPAddress.Parse(Gateway))) &&
                DnsAdapter.Route("1.1.1.1") == index && DnsAdapter.Route("208.67.222.222") == index;
        }
        catch (NetworkInformationException) { return false; }
    }
}
