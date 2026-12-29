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

internal static partial class HealthCheck
{
    internal static readonly string[] Required = ["bin/winws2.exe","bin/WinDivert.dll","bin/WinDivert64.sys",
        "bin/"+VpnTunnel.AppBinary,"ai/wintun.dll",
        "bin/cygwin1.dll","lua/zapret-lib.lua","lua/zapret-antidpi.lua","lists/list-google.txt",
        "lists/list-general.txt","lists/ipset-all.txt","ai/xray.exe","lua/blobs.lua",
        "lists/list-exclude.txt","lists/ipset-exclude.txt","lists/ipset-telegram.txt"];
    internal static string[] Missing(string core) => Required.Where(path => !File.Exists(Path.Combine(core,path))).ToArray();
    private static string L(string ru,string en) => UiText.English ? en : ru;
    private const HealthLevel Ok = HealthLevel.Ok, Info = HealthLevel.Info, Warn = HealthLevel.Warning;
    private static HealthItem Unavailable(string name) => new(name,L("Не удалось проверить. Повторите позже.","Check unavailable. Try again later."),Warn);

    internal static HealthItem Proxy(int flags, bool own, bool expected)
    {
        string name=L("Системный прокси","System proxy");
        if ((flags & 2)!=0 || ((flags & 4)!=0 && !own))
            return new(name,L("Включён сторонний прокси или PAC. Это может влиять на VPN.",
                "An external proxy or PAC is active. This can affect VPN."),Warn);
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
        string startup=L("Автозапуск","Startup");
        Add(startup,()=>LoginTask.PointsToOtherCopy()
            ? new(startup,L("Windows запускает другую копию ZapretUI. Включите автозапуск в нужной версии.",
                "Windows starts another copy of ZapretUI. Enable startup in the intended version."),Warn)
            : new(startup,L("Другая копия в автозапуске Windows не обнаружена.",
                "No other copy detected in Windows startup."),Info));
        string files=L("Файлы программы","Application files");
        Add(files,()=>{
            var missing=Missing(core);
            if (missing.Length == 0)
            {
                try { using var verified = RuntimeIntegrity.Verify(core, true); }
                catch (IOException ex) { return new(files,ex.Message,Warn); }
            }
            return missing.Length==0
                ? new(files,L($"Контрольные суммы движка и Xray совпадают.",$"Engine and Xray checksums verified."),Ok)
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

    // Only fixed check labels, built-in file names and timings. No raw logs or exceptions.
    internal static string Report(IEnumerable<HealthItem> rows,bool network=false,bool transfers=false)
    {
        var output=new StringBuilder("ZapretUI ").AppendLine(GitHubUpdates.Current.ToString(3));
        output.AppendLine(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"));
        var items=rows.OrderByDescending(row=>row.Warning).ToArray();
        output.AppendLine($"Mode={(transfers?"LOCAL+NETWORK+TRANSFER":network?"LOCAL+NETWORK":"LOCAL")} · Checks={items.Length} · Warnings={items.Count(x=>x.Warning)}");
        if(!network) output.AppendLine(L("Сетевые запросы не выполнялись.","Network checks were not run."));
        else if(transfers) output.AppendLine(L(
            "Передача данных · отдельные HTTPS-запросы без системного прокси. Время от начала запроса. Проверка страниц и файлов не подтверждает воспроизведение видео и работу звонков.",
            "Data transfer · separate HTTPS requests without the system proxy. Times from request start. Page and file checks cannot confirm video playback or voice calls."));
        else output.AppendLine(L("TLS не проверяет воспроизведение, звонки или вход в аккаунт.","TLS checks do not test playback, calls or sign-in."));
        foreach(var row in items) output.Append('[').Append(row.Level).Append("] ").Append(row.Name).Append(" — ").AppendLine(row.Detail);
        return output.ToString();
    }
}
