using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Principal;

namespace ZapretUI.Services;

internal static partial class HealthCheck
{
    internal static string Code(string? value) => value switch
    {
        "A1" or "V1" or "V2" or "V3" or "V4" or "V5" or "V6" or "M1" or "M2" or "L2" or "L3" or "S1" or "C1" or "D1" => value,
        _ => "—"
    };

    internal static string StrategySummary(StrategyItem s)
    {
        string line = Code(s.ShortCode);
        if (s.Plan is { } p)
            line += $" [base={Code(p.Base)} YT={Code(p.Youtube)} YT-img={Code(p.Preview)} Discord={Code(p.Discord)} CDN={Code(p.Cdn ?? p.Base)} X={Code(p.X)}]";
        if (s.Services.Length == 0) return line;
        string latency = s.AvgLatencyMs is >=0 and <int.MaxValue ? $" {s.AvgLatencyMs} ms" : "";
        return line + $" {s.PassedCount}/{s.TotalCount}{latency} " +
            string.Join(" ",s.Services.Select(x=>!x.Success ? "FAIL" : x.Unstable ? "WARN" : "OK"));
    }

    internal static HealthItem DomainLists(string include, string exclude, string[]? activeVpn = null,
        string? builtInExclude = null)
    {
        static HashSet<string> Read(string? path) => File.Exists(path)
            ? File.ReadLines(path).Select(x => x.Split('#',2)[0].Trim().TrimEnd('.'))
                .Where(x => x.Length > 0 && x[0] is not ('!' or ';' or '/'))
                .ToHashSet(StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);
        static bool Matches(string name, HashSet<string> rules)
        {
            if (rules.Contains("^" + name)) return true;
            while (true)
            {
                if (rules.Contains(name)) return true;
                int dot = name.IndexOf('.');
                if (dot < 0) return false;
                name = name[(dot + 1)..];
            }
        }
        var a = Read(include);
        var b = Read(exclude);
        var system = Read(builtInExclude);
        var vpn = new HashSet<string>(activeVpn ?? [], StringComparer.OrdinalIgnoreCase);
        int overlap = 0, routed = 0;
        foreach (var entry in a)
        {
            string host = entry.TrimStart('^');
            if (Matches(host,b) || Matches(host,system)) overlap++;
            if (Matches(host,vpn)) routed++;
        }
        string text = L($"Обходить · {a.Count} / Исключения · {b.Count}", $"Bypass · {a.Count} / Exclusions · {b.Count}");
        if (overlap > 0) text += L($". Подпадают под исключения · {overlap}. Проверьте также родительские и встроенные домены.",
            $". Covered by exclusions · {overlap}. Check parent domains and built-in exclusions.");
        if (routed > 0) text += L($". Через VPN · {routed}. В браузерах с системным прокси маршрут HTTPS может отличаться.",
            $". Also routed via VPN · {routed}. HTTPS routing may differ in browsers using the system proxy.");
        return new(L("Домены","Domains"), text, overlap + routed > 0 ? Warn : Ok);
    }

    internal static IEnumerable<HealthItem> Support(string core,string include,string exclude,string[] domains,bool ai,int port,string[]? activeVpn = null)
    {
        HealthItem Check(string name,Func<HealthItem> probe)
        {
            try { return probe(); } catch(Exception) { return Unavailable(name); }
        }
        yield return Check("Windows",()=>{
            using var identity=WindowsIdentity.GetCurrent();
            bool admin=new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            return new("Windows",$"{Environment.OSVersion.Version} · {RuntimeInformation.OSArchitecture} · .NET {Environment.Version} · " +
                (admin ? L("интерфейс запущен с повышением","elevated interface") : L("обычные права","standard privileges")),admin ? Warn : Info);
        });
        yield return Check("ZapretUI.Network",()=> BrokerClient.Ready()
            ? new("ZapretUI.Network",L("служба доступна","service available"),Info)
            : new("ZapretUI.Network",L("проверьте установку службы","check service installation"),Warn));
        yield return Check("ZapretUI",()=>{
            using var p=Process.GetCurrentProcess();
            return new("ZapretUI",$"{p.WorkingSet64/1048576} MiB RAM · {p.PrivateMemorySize64/1048576} MiB private · " +
                $"CPU {p.TotalProcessorTime.TotalSeconds:F1} s / {(DateTime.Now-p.StartTime).TotalSeconds:F0} s · {Environment.ProcessorCount} CPU",Info);
        });
        yield return Check("IP",()=>{
            var adapters=NetworkInterface.GetAllNetworkInterfaces().Where(n=>n.OperationalStatus==OperationalStatus.Up &&
                n.NetworkInterfaceType!=NetworkInterfaceType.Loopback).ToArray();
            var ip=adapters.Select(n=>n.GetIPProperties()).ToArray();
            int gateways=ip.Count(i=>i.GatewayAddresses.Count>0);
            int dns=ip.Count(i=>i.DnsAddresses.Count>0);
            var addresses=ip.SelectMany(i=>i.UnicastAddresses).Select(a=>a.Address).ToArray();
            string v4=addresses.Any(a=>a.AddressFamily==AddressFamily.InterNetwork) ? "+" : "−";
            string v6=addresses.Any(a=>a.AddressFamily==AddressFamily.InterNetworkV6 && !a.IsIPv6LinkLocal) ? "+" : "−";
            return new("IP",L($"Адаптеров · {ip.Length}, со шлюзом · {gateways}, с DNS · {dns}",$"Adapters · {ip.Length}, with gateway · {gateways}, with DNS · {dns}")+
                $" · IPv4 {v4} / IPv6 {v6} · Wi-Fi {adapters.Count(a=>a.NetworkInterfaceType==NetworkInterfaceType.Wireless80211)}",Info);
        });
        yield return Check("Core",()=>{
            var empty=Required.Where(f=>File.Exists(Path.Combine(core,f)) && new FileInfo(Path.Combine(core,f)).Length==0).ToArray();
            return new("Core",empty.Length>0 ? L("Пустые файлы · ","Empty files · ")+string.Join(", ",empty)
                : L("Среди найденных файлов нет пустых.","No empty files among those found."),empty.Length>0 ? Warn : Info);
        });
        yield return Check(L("Домены","Domains"),()=>DomainLists(include,exclude,activeVpn,Path.Combine(core,"lists","list-exclude.txt")));
        yield return Check("AG_LS_PROXY",()=>{
            bool configured=AiDesktop.HasAntigravityProxy(AiServices.DomainsFor([AiServices.Sites[0]]));
            return new("AG_LS_PROXY",configured
                ? L("Задан отдельный прокси. Проверьте AI Unlocker и перезапустите Antigravity.","Separate proxy configured. Check AI Unlocker and restart Antigravity.")
                : L("Отдельный прокси в Windows не задан.","No separate proxy configured in Windows."),
                configured && AiDesktop.HasAntigravity(domains) ? Warn : Info);
        });
        yield return Check("AI Services",()=>{
            if(!ai) return new("AI Services",L("Туннель отключён.","Tunnel off."),Info);
            var listeners=IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
            bool ready=listeners.Any(x=>x.Port==port && IPAddress.IsLoopback(x.Address));
            var targets=AiDesktop.For(domains).ToArray();
            int bound=targets.Count(t=>listeners.Any(x=>x.Port==443 && x.Address.Equals(IPAddress.Parse(t.Address))));
            var hosts=File.ReadLines(Path.Combine(Environment.SystemDirectory,"drivers","etc","hosts"))
                .Select(l=>l.Split('#',2)[0].Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries)).Where(a=>a.Length>1).ToList();
            int mapped=targets.Count(t=>hosts.Where(a=>a.Skip(1).Contains(t.Name,StringComparer.OrdinalIgnoreCase))
                .Select(a=>a[0]).Distinct().SequenceEqual([t.Address]));
            bool good=ready && bound==targets.Length && mapped==targets.Length;
            return new("AI Services",$"Xray · {(ready?"OK":"FAIL")} · TCP 443 · {bound}/{targets.Length} · hosts · {mapped}/{targets.Length}"+
                (good?"":L(". Переподключите AI Services.",". Reconnect AI Services.")),good?Ok:Warn);
        });
    }

    internal static async Task<HealthItem[]> Network(string[] activeDomains,CancellationToken ct)
    {
        string[] sites=["github.com","api.github.com","www.youtube.com","i.ytimg.com","discord.com","cdn.discordapp.com","x.com"];
        var desktop=AiDesktop.For(activeDomains).Where(t=>t.Name is "chatgpt.com" or "api.openai.com" or "aicode.googleapis.com" or "daily-cloudcode-pa.googleapis.com" or "cloudcode-pa.googleapis.com");
        return await Task.WhenAll(sites.Select(h=>Probe(h,null,ct)).Concat(desktop.Select(t=>Probe(t.Name,t.Address,ct))));
    }

    internal static async Task<HealthItem> CheckAi(AiServices.Site site,Func<string,CancellationToken,Task<int>> test,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string label=site.Name+" · VPN";
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        var watch=Stopwatch.StartNew();
        try
        {
            int status=await test(site.Domains[0],limit.Token);
            string detail=$"HTTP {status} · {watch.ElapsedMilliseconds} ms";
            return status switch {
                >=200 and <300 => new(label,detail,Ok),
                >=300 and <400 => new(label,detail+L(" · перенаправление"," · redirect"),Info),
                401 => new(label,detail+L(" · требуется вход"," · sign-in required"),Info),
                403 => new(label,detail+L(" · отказ для запроса без входа"," · anonymous request denied"),Warn),
                429 => new(label,detail+L(" · повторите позже"," · try again later"),Warn),
                _ => new(label,detail,Warn)
            };
        }
        catch(Exception ex) when(!ct.IsCancellationRequested)
        {
            string reason=ex switch {
                OperationCanceledException=>"TIMEOUT",
                System.Net.Http.HttpRequestException http=>http.HttpRequestError.ToString(),
                _=>"FAILED"
            };
            return new(label,$"{reason} · {watch.ElapsedMilliseconds} ms. "+L("Проверьте сервер VPN.","Check the VPN server."),Warn);
        }
    }

    private static async Task<HealthItem> Probe(string host,string? expected,CancellationToken ct)
    {
        try { return await ConnectHost(host,expected,ct); }
        catch(Exception) when(!ct.IsCancellationRequested) { return Unavailable(host); }
    }

    private static async Task<HealthItem> ConnectHost(string host,string? expected,CancellationToken ct)
    {
        using var client=new TcpClient(Socket.OSSupportsIPv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork);
        if(Socket.OSSupportsIPv6) client.Client.DualMode=true;
        return await Measure(host,expected,t=>Dns.GetHostAddressesAsync(host,t),
            (addresses,t)=>client.ConnectAsync(addresses,443,t).AsTask(),
            async t=>{
                using var tls=new SslStream(client.GetStream());
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions{TargetHost=host},t);
                return tls.SslProtocol;
            },ct);
    }

    internal static async Task<HealthItem> Measure(string host,string? expected,Func<CancellationToken,Task<IPAddress[]>> resolve,
        Func<IPAddress[],CancellationToken,Task> connect,Func<CancellationToken,Task<SslProtocols>> handshake,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        string stage="DNS", detail="";
        var watch=Stopwatch.StartNew();
        try
        {
            var addresses=await resolve(limit.Token);
            if(addresses.Length==0) throw new SocketException((int)SocketError.HostNotFound);
            detail=$"DNS {watch.ElapsedMilliseconds} ms · ";
            if(expected!=null && addresses.Any(a=>!a.Equals(IPAddress.Parse(expected))))
                return new(host,detail+L("Маршрут AI Services изменён. Переподключите сервис.","AI Services route changed. Reconnect it."),Warn);
            if(expected==null && addresses.All(a=>IPAddress.IsLoopback(a) || a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any)))
                return new(host,detail+L("Только локальные адреса. Проверьте DNS и hosts.","Local addresses only. Check DNS and hosts."),Warn);
            stage="TCP";
            watch.Restart();
            await connect(addresses,limit.Token);
            detail+=$"TCP {watch.ElapsedMilliseconds} ms · ";
            stage="TLS";
            watch.Restart();
            var protocol=await handshake(limit.Token);
            string version=protocol switch { SslProtocols.Tls13=>"TLS 1.3", SslProtocols.Tls12=>"TLS 1.2", _=>protocol.ToString() };
            return new(host,detail+$"{version} · {watch.ElapsedMilliseconds} ms",Ok);
        }
        catch(Exception ex) when(!ct.IsCancellationRequested)
        {
            string reason=ex switch { OperationCanceledException=>"TIMEOUT", SocketException s=>s.SocketErrorCode.ToString(),
                AuthenticationException=>"TLS_AUTH", IOException=>"IO", _=>"FAILED" };
            string tip=stage switch {
                "DNS" when host.EndsWith("youtube.com",StringComparison.OrdinalIgnoreCase) &&
                    ex is SocketException { SocketErrorCode: SocketError.HostNotFound } =>
                    L("Домен не найден через текущий DNS. Некоторые провайдеры подменяют ответы 1.1.1.1 и 8.8.8.8 для YouTube — включите DoH или выберите другой DNS (например, 1.0.0.1, 9.9.9.9 или DNS провайдера).",
                      "Domain not found via current DNS. Some ISPs spoof 1.1.1.1 and 8.8.8.8 for YouTube — enable DoH or switch DNS (e.g. 1.0.0.1, 9.9.9.9 or ISP DNS)."),
                "DNS"=>L("Проверьте DNS.","Check DNS."),
                "TCP"=>L("Проверьте доступ к порту 443.","Check access to port 443."),
                "TLS" when ex is OperationCanceledException=>L("Повторите с другой стратегией и сравните.","Compare with another strategy."),
                _=>L("Проверьте часы Windows и фильтрацию HTTPS.","Check system time and HTTPS filters.") };
            return new(host,detail+$"{stage} {reason} · {watch.ElapsedMilliseconds} ms. "+tip,Warn);
        }
    }
}
