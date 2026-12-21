using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace ZapretUI.Services;

internal enum HealthLevel { Ok, Info, Warning }
internal sealed record HealthItem(string Name, string Detail, HealthLevel Level)
{
    public string Title => Name;
    public string Description => Detail;
    public string Symbol => Level switch { HealthLevel.Ok => "✓", HealthLevel.Warning => "!", _ => "i" };
    public bool Warning => Level == HealthLevel.Warning;
    public bool Neutral => Level == HealthLevel.Info;
}

internal static class HealthCheck
{
    internal static readonly string[] Required = ["bin/winws2.exe","bin/WinDivert.dll","bin/WinDivert64.sys",
        "bin/cygwin1.dll","lua/zapret-lib.lua","lua/zapret-antidpi.lua","lists/list-google.txt",
        "lists/list-general.txt","lists/ipset-all.txt","ai/xray.exe","strategies.json"];
    internal static string[] Missing(string core) => Required.Where(path => !File.Exists(Path.Combine(core,path))).ToArray();
    private static string L(string ru,string en) => UiText.English ? en : ru;
    private const HealthLevel Ok = HealthLevel.Ok, Info = HealthLevel.Info, Warn = HealthLevel.Warning;
    private static HealthItem Unavailable(string name) => new(name,L("Не удалось проверить. Повторите позже.","Check unavailable. Try again later."),Warn);

    internal static HealthItem Proxy(int flags, bool own, bool expected)
    {
        string name=L("Системный прокси","System proxy");
        if ((flags & 2)!=0 || ((flags & 4)!=0 && !own))
            return new(name,L("Включён сторонний прокси или PAC. Это может влиять на AI Services.",
                "An external proxy or PAC is active. This can affect AI Services."),Warn);
        if (expected && ((flags & 4)==0 || !own))
            return new(name,L("Маршрут ZapretUI изменился. Переподключите сервис.","ZapretUI route changed. Reconnect the service."),Warn);
        return new(name,own && (flags & 4)!=0 ? L("Используется сценарий ZapretUI.","ZapretUI PAC is active.") :
            L("Ручной прокси и PAC выключены.","Manual proxy and PAC are off."),Ok);
    }

    internal static HealthItem Engine(bool running,int other) =>
        other>0 ? new("WinWS",L("Найден другой процесс WinWS. Проверьте, нет ли второй копии.","Another WinWS process is running. Check for duplicate instances."),Warn)
        : running ? new("WinWS",L("Движок ZapretUI запущен.","ZapretUI engine is running."),Ok)
        : new("WinWS",L("Стратегия отключена.","Strategy is off."),Info);

    internal static List<HealthItem> Local(string core,int? pid,bool bridge,string? route)
    {
        var rows=new List<HealthItem>();
        void Add(string name,Func<HealthItem> check)
        {
            try { rows.Add(check()); }
            catch(Exception) { rows.Add(Unavailable(name)); }
        }
        string net=L("Сеть Windows","Windows network");
        Add(net,()=>NetworkInterface.GetIsNetworkAvailable()
            ? new(net,L("Есть активный сетевой адаптер.","A network adapter is active."),Ok)
            : new(net,L("Нет активной сети. Проверьте подключение.","No network. Check your connection."),Warn));
        Add("WinWS",()=>{
            int other=0;
            foreach(var name in new[]{"winws","winws2"})
            {
                var processes=Process.GetProcessesByName(name);
                try { other+=processes.Count(p=>p.Id!=pid); }
                finally { foreach(var process in processes) process.Dispose(); }
            }
            return Engine(pid.HasValue,other);
        });
        string files=L("Файлы программы","Application files");
        Add(files,()=>{
            var missing=Missing(core);
            return missing.Length==0
                ? new(files,L($"На месте все {Required.Length} файлов, включая WinDivert.",$"All {Required.Length} files present, including WinDivert."),Ok)
                : new(files,L("Переустановите приложение. Нет файлов — ","Reinstall the app. Missing files — ")+string.Join(", ",missing),Warn);
        });
        Add("Telegram",()=>{
            var listening=IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(x=>
                x.Port==TelegramWsProxy.DefaultPort && (IPAddress.IsLoopback(x.Address)||x.Address.Equals(IPAddress.Any)||x.Address.Equals(IPAddress.IPv6Any)));
            if(bridge!=listening) return new("Telegram",bridge
                ? L("Порт моста недоступен. Перезапустите мост.","Bridge port unavailable. Restart the bridge.")
                : L("Порт моста занят. Проверьте другие прокси.","Bridge port in use. Check other proxies."),Warn);
            return bridge ? new("Telegram",L("Мост принимает локальные подключения.","Bridge is listening locally."),Ok)
                : new("Telegram",L("Мост выключен. Порт свободен.","Bridge off. Port available."),Info);
        });
        Add(L("Системный прокси","System proxy"),()=>{
            var proxy=AiRouting.Read();
            return Proxy(proxy.Flags,route!=null && proxy.Url==route,route!=null);
        });
        return rows;
    }

    private const string Target = "github.com";
    internal static Task<HealthItem[]> Network(CancellationToken ct) =>
        RunNetwork(token => Dns.GetHostAddressesAsync(Target,token), Connect, ct);

    private static async Task Connect(IPAddress[] addresses, CancellationToken ct)
    {
        using var socket=new TcpClient(Socket.OSSupportsIPv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork);
        if(Socket.OSSupportsIPv6) socket.Client.DualMode=true;

        await socket.ConnectAsync(addresses,443,ct);
        using var tls=new SslStream(socket.GetStream());
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions{TargetHost=Target},ct);
    }

    internal static async Task<HealthItem[]> RunNetwork(
        Func<CancellationToken,Task<IPAddress[]>> resolve,
        Func<IPAddress[],CancellationToken,Task> connect, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        var watch=Stopwatch.StartNew();
        HealthItem dns;
        IPAddress[] addresses;
        try
        {
            addresses=await resolve(limit.Token);
            if(addresses.Length==0) throw new SocketException();
            dns=new("DNS",L($"Адрес github.com получен за {watch.ElapsedMilliseconds} мс.",$"Resolved github.com in {watch.ElapsedMilliseconds} ms."),Ok);
        }
        catch(Exception) when(!ct.IsCancellationRequested)
        {
            return [new("DNS",L("Не удалось найти github.com. Проверьте DNS.","Cannot resolve github.com. Check DNS."),Warn),
                new("TLS",L("Пропущено из-за ошибки DNS.","Skipped because DNS failed."),Info)];
        }
        try
        {
            watch.Restart();
            await connect(addresses,limit.Token);
            return [dns,new("TCP + TLS",L($"Соединение с github.com за {watch.ElapsedMilliseconds} мс.",$"Connected to github.com in {watch.ElapsedMilliseconds} ms."),Ok)];
        }
        catch(Exception) when(!ct.IsCancellationRequested)
        {
            return [dns,new("TCP + TLS",L("Нет прямого подключения к github.com. Проверьте сеть и прокси.",
                "Direct connection to github.com failed. Check your network and proxy."),Warn)];
        }
    }

    // Only fixed check labels, built-in file names and timings. No raw logs or exceptions.
    internal static string Report(IEnumerable<HealthItem> rows)
    {
        var output=new StringBuilder("ZapretUI ").AppendLine(GitHubUpdates.Current.ToString(3));
        foreach(var row in rows) output.Append('[').Append(row.Level).Append("] ").Append(row.Name).Append(" — ").AppendLine(row.Detail);
        return output.ToString();
    }
}
