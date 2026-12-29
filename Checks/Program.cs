using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ZapretUI.Services;

// Local fixtures only. No real VPN credentials, Windows hosts, registry edits or external requests.
if (args.Contains("--wait-for-job")) { Thread.Sleep(8000); return; }
int passed = 0;
void Check(bool ok,string test)
{
    if (!ok) throw new Exception(test);
    passed++;
}
void Reject(Action action,string test)
{
    try { action(); }
    catch(Exception e) when (e is IOException or AiServices.ConfigError) { passed++; return; }
    throw new Exception(test);
}

{
    var token = CancellationToken.None;
    Task<IPAddress[]> ResolveOk(CancellationToken _) => Task.FromResult(new[]{IPAddress.Parse("192.0.2.1")});
    Task<System.Security.Authentication.SslProtocols> Handshake(CancellationToken _) => Task.FromResult(System.Security.Authentication.SslProtocols.Tls13);
    var ok=await HealthCheck.Measure("github.com",null,ResolveOk,(_,_)=>Task.CompletedTask,Handshake,token);
    Check(ok.Level==HealthLevel.Ok && ok.Detail.Contains("TLS 1.3") && ok.Detail.Contains("TCP"),"all network stages");
    var denied=await HealthCheck.CheckAi(AiServices.Sites[0],(_,_)=>Task.FromResult(403),token);
    Check(denied.Warning && denied.Detail.Contains("403"),"AI denied");
    var bad=await HealthCheck.CheckAi(AiServices.Sites[1],(_,_)=>throw new HttpRequestException("private"),token);
    Check(bad.Warning && !bad.Detail.Contains("private"),"AI exception sanitised");
    bool called=false;
    var blocked=await HealthCheck.Measure("x.com",null,_=>Task.FromResult(new[]{IPAddress.Loopback}),(_,_)=>{called=true;return Task.CompletedTask;},Handshake,token);
    Check(blocked.Warning && !called,"skip loopback target");
    var dns=await HealthCheck.Measure("github.com",null,_=>Task.FromResult(Array.Empty<IPAddress>()),(_,_)=>{called=true;return Task.CompletedTask;},Handshake,token);
    Check(!called && dns.Warning && dns.Detail.Contains("HostNotFound"),"no TCP without DNS");
    var ytDns=await HealthCheck.Measure("www.youtube.com",null,_=>Task.FromResult(Array.Empty<IPAddress>()),(_,_)=>{called=true;return Task.CompletedTask;},Handshake,token);
    Check(!called && ytDns.Warning && ytDns.Detail.Contains("1.1.1.1"),"YouTube DNS spoofing hint");
    var misroute=await HealthCheck.Measure("chatgpt.com","127.74.26.1",ResolveOk,(_,_)=>{called=true;return Task.CompletedTask;},Handshake,token);
    Check(!called && misroute.Warning,"prevent direct connection on lost route");
    var tcp=await HealthCheck.Measure("github.com",null,ResolveOk,(_,_)=>throw new SocketException((int)SocketError.ConnectionRefused),Handshake,token);
    Check(tcp.Warning && tcp.Detail.Contains("TCP ConnectionRefused"),"TCP refused");
    var tls=await HealthCheck.Measure("github.com",null,ResolveOk,(_,_)=>Task.CompletedTask,_=>throw new IOException("private-host.example"),token);
    Check(tls.Warning && tls.Detail.Contains("TLS IO") && !HealthCheck.Report([tls],true).Contains("private-host"),"TLS privacy");
    var timed=await HealthCheck.Measure("github.com",null,ResolveOk,(_,_)=>throw new OperationCanceledException(),Handshake,token);
    Check(timed.Warning && timed.Detail.Contains("TCP TIMEOUT"),"timeout visible");
    try {await HealthCheck.Measure("github.com",null,ResolveOk,(_,_)=>Task.CompletedTask,Handshake,new CancellationToken(true));Check(false,"cancel");}
    catch(OperationCanceledException){Check(true,"network cancelled");}
    var mixedDns=await HealthCheck.Measure("example.org",null,_=>Task.FromResult(new[]{IPAddress.Parse("8.8.8.8"),IPAddress.Loopback}),
        (_,_)=>{called=true;return Task.CompletedTask;},Handshake,token,publicOnly:true);
    Check(!called && mixedDns.Warning && mixedDns.Detail.Contains("DNS"),"no direct connection to mixed private/public result");
    var history=new SupportEvents();
    history.Observe("Bad Gateway user@example.org");
    for(int i=0;i<35;i++) history.Observe("TIMEOUT https://secret/ 198.51.100.12");
    history.Observe("[TG-WS] Разрыв сессии: C:/Users/jane");
    string report=HealthCheck.Report([history.Snapshot(),tcp],true);
    Check(report.Contains("TIMEOUT ×29") && report.Contains("TG_DISCONNECT") && !report.Contains("GATEWAY"),"event limit");
    Check(!report.Contains("secret") && !report.Contains("198.51") && !report.Contains("jane"),"event privacy");
    Check(report.IndexOf("TCP ConnectionRefused")<report.IndexOf("TIMEOUT"),"warnings first");
    history.Clear();
    Check(!history.Snapshot().Detail.Contains("TIMEOUT"),"clear support events");
    Check(HealthCheck.Code("V3")=="V3" && HealthCheck.Code("V3 secret")=="—","profile whitelist");
    var lists=Directory.CreateTempSubdirectory();
    try {
        string a=Path.Combine(lists.FullName,"a"), b=Path.Combine(lists.FullName,"b");
        File.WriteAllText(a,"private.example # comment");
        File.WriteAllText(b,"PRIVATE.example.");
        var overlap=HealthCheck.DomainLists(a,b);
        Check(overlap.Warning && !overlap.Detail.Contains("private"),"overlap without names");
        File.WriteAllText(b,"other.example");
        Check(!HealthCheck.DomainLists(a,b).Warning,"lists independent");
        Check(DomainRules.Normalize("https://WWW.RuTracker.org/forum/index.php?t=1")=="rutracker.org","quick add URL");
        Check(DomainRules.Normalize("https://WWW.RuTracker.org/forum/",true)=="www.rutracker.org","probe precise host");
        Check(DomainRules.Normalize("^WWW.Example.org")=="^www.example.org","exact-match host");
        Check(DomainRules.Normalize("https://user@example.org")==null && DomainRules.Normalize("a..org")==null,"invalid host");
        Check(DomainRules.Normalize("пример.рф")=="xn--e1afmkfd.xn--p1ai","domain IDN");
        File.WriteAllText(a,"rutracker.org\n");
        File.WriteAllText(b,"^forum.rutracker.org\n");
        DomainRules.Result Match(string name)=>DomainRules.Match(name,a,b,lists.FullName,["test.example"]);
        Check(Match("forum.rutracker.org") is { Included:true,Excluded:true },"exact exclusion");
        Check(Match("a.forum.rutracker.org") is { Included:true,Excluded:false },"exact exclusion boundary");
        Check(!Match("abcrutracker.org").Included && Match("cdn.test.example").Vpn,"suffix boundary and VPN");
        File.WriteAllText(Path.Combine(lists.FullName,"list-exclude.txt"),"rutracker.org");
        Check(Match("www.rutracker.org").Excluded,"built-in parent exclusion");
    } finally { lists.Delete(true); }
}
{
    Check(VpnSites.Selected(new AppSettings()).Length==0,"custom route default empty");
    Check(VpnSites.TryParse("https://EXAMPLE.org/path?key=secret#token\r\nexample.org.\n\nфото.рф",out var custom,out _) &&
        custom.Length==2 && custom.Contains("example.org") && custom.Any(x=>x.StartsWith("xn--")),"URL, IDN and duplicates");
    foreach(var invalid in new[]{"javascript:alert(1)","127.0.0.1","*.example.org","https://a:b@site.com","site.com:8080","localhost","site.local","my site.com","a..b","foo_bar.net","[::1]"})
        Check(!VpnSites.TryParse("normal.org\n"+invalid,out var none,out int err) && err==2 && none.Length==0,"invalid custom domain "+invalid);
    Check(VpnSites.TryParse("  \r\n",out var cleared,out _) && cleared.Length==0,"remove all");
    Check(!VpnSites.TryParse(string.Join("\n",Enumerable.Range(0,101).Select(i=>$"site{i}.org")),out _,out int excess) && excess==-1,"limit custom domains");
    var saved=JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(new AppSettings{AiSelectedSites=[],VpnCustomDomains=custom}))!;
    Check(VpnSites.Selected(saved).SequenceEqual(custom) && saved.AiSelectedSites!.Length==0,"custom-only settings");
    var profile=AiServices.Parse("trojan://test@vpn.example.invalid:443");
    var cfg=AiServices.Config(profile,["chatgpt.com","example.org"],10801,10802,[]);
    Check(cfg.Contains("domain:example.org") && !cfg.Contains("dokodemo-door"),"custom domains never create desktop listeners");
    var mix=AiServices.DomainsFor([AiServices.Sites[0]]);
    var mixedVpn=AiServices.Config(profile,[..mix,"example.org"],10801,10802,mix);
    Check(mixedVpn.Contains("domain:example.org") && mixedVpn.Contains("domain:gemini.google.com") &&
        !mixedVpn.Contains("dokodemo-door"),"Gemini plus custom stays browser-only");
    var openAiSites=AiServices.DomainsFor([AiServices.Sites.Single(site=>site.Name=="ChatGPT + Codex")]);
    var desktopVpn=AiServices.Config(profile,[..openAiSites,"example.org"],10801,10802,openAiSites);
    Check(desktopVpn.Contains("domain:example.org") && desktopVpn.Contains("dokodemo-door"),"OpenAI plus custom");
    Check(AiTunnel.ObservedRoute("test accepted //example.org:443 [local -> vpn]",mix)==null,"custom routes not logged");
    foreach (string input in new[]{"twitch.tv","https://WWW.TWITCH.TV/test?x=private","twitch.tv\nTTvnw.net"})
    {
        Check(VpnSites.TryParse(input,out var sites,out _),"parse Twitch "+input);
        var twitchRoutes=VpnSites.Routes(mix,sites);
        var pac=AiRouting.Script(twitchRoutes,10201,10202);
        var tunnel=AiServices.Config(profile,twitchRoutes,10201,10203,mix);
        var match=twitchRoutes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        Check(match.Count==twitchRoutes.Length && mix.All(match.Contains) && !pac.Contains("private"),"VPN routes unique and preserve AI");
        foreach(var host in new[]{"usher.ttvnw.net","eun11.playlist.ttvnw.net","test.j.cloudfront.hls.ttvnw.net",
            "www.twitch.tv","gql.twitch.tv","k.twitchcdn.net","static-cdn.jtvnw.net","test.rufio.hls.live-video.net"})
            Check(DomainRules.Matches(host,match),"VPN covers stream "+host);
        foreach(var suffix in VpnSites.TwitchPlayback)
            Check(pac.Contains($"\"{suffix}\"") && tunnel.Contains($"\"domain:{suffix}\""),"same PAC and Xray rules "+suffix);
        foreach(var other in new[]{"nottwitch.tv","elsewhere.live-video.net","ttvnw.net.example.org","test.cloudfront.net","twitch.tv.invalid"})
            Check(!DomainRules.Matches(other,match),"unrelated domains unchanged "+other);
    }
    Check(VpnSites.Routes([],["clips.twitch.tv"]).SequenceEqual(["clips.twitch.tv"]) &&
        VpnSites.Routes([],[]).Length==0,"narrow selection and removing Twitch do not leave routes");
}
// Diagnostics use synthetic state. A report must never contain arbitrary proxy URLs or paths.
{
    Check(HealthCheck.Engine(false,0).Neutral,"idle engine normal");
    Check(!HealthCheck.Engine(true,0).Warning && HealthCheck.Engine(true,1).Warning,"external engine");
    Check(HealthCheck.Proxy(5,true,true).Level==HealthLevel.Ok,"own PAC");
    Check(HealthCheck.Proxy(5,false,false).Warning,"external PAC");
    Check(HealthCheck.Proxy(3,false,false).Warning,"manual proxy");
    Check(!HealthCheck.Proxy(9,false,false).Warning,"automatic detection");
    Check(HealthCheck.Proxy(1,false,true).Warning,"lost PAC");
    string dir = Directory.CreateTempSubdirectory("zapret-health-").FullName;
    try
    {
        Check(HealthCheck.Missing(dir).Length==HealthCheck.Required.Length,"missing core");
        foreach(string rel in HealthCheck.Required)
        {
            string file=Path.Combine(dir,rel);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file,"fixture");
        }
        Check(HealthCheck.Missing(dir).Length==0,"core present");
        var snapshot=HealthCheck.Local(dir,null,false,"http://127.0.0.1/private-pac");
        Check(snapshot.Count==6 && snapshot.Any(row=>row.Name is "Автозапуск" or "Startup") && !HealthCheck.Report(snapshot).Contains("private-pac") && !HealthCheck.Report(snapshot).Contains(dir),"local snapshot");
        File.Delete(Path.Combine(dir,"bin/WinDivert64.sys"));
        Check(HealthCheck.Missing(dir).SequenceEqual(new[]{"bin/WinDivert64.sys"}),"missing driver");
        foreach(var lang in new[]{"ru","en"})
        {
            UiText.SetLanguage(lang);
            var report=HealthCheck.Report([HealthCheck.Proxy(5,false,false),HealthCheck.Engine(true,1)]);
            Check(!report.Contains(dir) && !report.Contains("http") && !report.Contains("127.0.0.1") &&
                report.Contains(lang=="ru"?"Системный прокси":"System proxy"),"safe report "+lang);
        }
    }
    finally { UiText.SetLanguage("ru"); Directory.Delete(dir,true); }
}
{
    var resultPoints=new List<System.Windows.Point>();
    foreach(int length in new[]{64,144})
    for(int phase=0;phase<40;phase++)
    {
        var points=Enumerable.Range(0,length+1).Select(i=>new System.Windows.Point(i, 100*Math.Sin(i*.13+phase)+17*Math.Cos(i*.6-phase))).ToArray();
        WavePath.Simplify(points[0],points.AsSpan(1),.24,resultPoints);
        var anchor=points[0];
        double max=0;
        foreach(var end in resultPoints)
        {
            for(int i=(int)anchor.X+1;i<end.X;i++)
                max=Math.Max(max,Math.Abs(points[i].Y-(anchor.Y+(end.Y-anchor.Y)*(i-anchor.X)/(end.X-anchor.X))));
            anchor=end;
        }
        Check(max<=.24000001 && anchor==points[^1],"wave tolerance "+phase);
    }
}
using(var tgTest=new TelegramWsProxy())
{
    var clock=new TelegramTestClock();
    var warnings=new System.Collections.Concurrent.ConcurrentQueue<string>();
    tgTest.LogReceived+=warnings.Enqueue;
    tgTest.RecordDirectTimeout(new CancellationToken(true),clock);
    Check(tgTest.TimeoutSnapshot().Count==0 && warnings.IsEmpty,"cancel is not a Telegram timeout");
    Parallel.For(0,1000,_=>tgTest.RecordDirectTimeout(default,clock));
    Check(tgTest.TimeoutSnapshot().Count==1000 && warnings.IsEmpty,"concurrent timeout burst silent");
    tgTest.RelayOpened(default);
    tgTest.RelayOpened(default);
    tgTest.RelayClosed(default);
    for(int i=0;i<90;i++)
    {
        clock.Seconds+=8;
        tgTest.RecordDirectTimeout(default,clock);
    }
    Check(tgTest.TimeoutSnapshot().Count==1090 && warnings.IsEmpty,"one working relay suppresses warnings");
    tgTest.RelayClosed(default);
    tgTest.RecordDirectTimeout(default,clock);
    clock.Seconds+=300;
    tgTest.RecordDirectTimeout(default,clock);
    Check(warnings.IsEmpty,"isolated timeouts silent");
    for(int i=0;i<3;i++){
        clock.Seconds+=10;
        Parallel.For(0,25,_=>tgTest.RecordDirectTimeout(default,clock));
        Check(warnings.Count==(i==2?1:0),"outage threshold");
    }
    clock.Seconds+=8;
    tgTest.RecordDirectTimeout(default,clock);
    Check(warnings.Count==1,"outage warning once");
    tgTest.RelayOpened(default);
    tgTest.RelayClosed(default);
    for(int i=0;i<5;i++){
        clock.Seconds+=8;
        tgTest.RecordDirectTimeout(default,clock);
    }
    Check(warnings.Count==2,"recovery re-arms outage report");
    tgTest.ClearTimeouts();
    tgTest.RecordDirectTimeout(default,clock);
    Check(tgTest.TimeoutSnapshot().Count==1 && warnings.Count==2,"clear resets timeout counter");
    int notices=0;
    Parallel.For(0,1000,_=>{if(tgTest.FirstDirectNotice())Interlocked.Increment(ref notices);});
    Check(notices==1,"parallel direct notifications");
}
using(var tgTest=new TelegramWsProxy())
using(var local=new TcpListener(IPAddress.Loopback,0))
using(var destination=new TcpListener(IPAddress.Loopback,0))
using(var deadline=new CancellationTokenSource(8000))
{
    var logs=new System.Collections.Concurrent.ConcurrentQueue<string>();
    tgTest.LogReceived+=logs.Enqueue;
    local.Start(); destination.Start();
    var handle=typeof(TelegramWsProxy).GetMethod("HandleClientAsync",BindingFlags.Instance|BindingFlags.NonPublic)!;
    var ct=deadline.Token;
    int port=((IPEndPoint)destination.LocalEndpoint).Port;
    for(int i=0;i<4;i++)
    {
        using var client=new TcpClient();
        await client.ConnectAsync((IPEndPoint)local.LocalEndpoint,ct);
        var accepted=await local.AcceptTcpClientAsync(ct);
        var session=(Task)handle.Invoke(tgTest,new object[]{accepted,ct})!;
        var stream=client.GetStream();
        await stream.WriteAsync(new byte[]{5,1,0},ct);
        await stream.ReadExactlyAsync(new byte[2],ct);
        await stream.WriteAsync(new byte[]{5,1,0,1,127,0,0,1,(byte)(port>>8),(byte)port},ct);
        byte[] denial = new byte[10];
        await stream.ReadExactlyAsync(denial,ct);
        Check(denial[1]==2 && !destination.Pending(),"SOCKS denied before local connection");
        client.Close();
        await session.WaitAsync(ct);
    }
    Check(logs.IsEmpty,"denied targets stay private");
}
var items = StrategyStore.Load();
Check(items.Count==13,"Strategy count");
foreach(var strategy in items.Append(StrategyStore.Restore(new("V3","V1","V2","S1","M1","V6"),items)!))
{
    var sections=string.Join(" ",strategy.Args).Split(" --new ");
    foreach(var transport in new[]{"--filter-tcp=80,443","--filter-udp=443"})
        Check(sections.Any(x=>x.Contains(transport) && x.Contains(@"\list-general-user.txt") && x.Contains("--import=h")),
            strategy.ShortCode+" domain rules "+transport);
    Check(sections.Any(x=>x.Contains("--template=h") && x.Contains(@"\list-exclude-user.txt")),
        strategy.ShortCode+" honors domain exclusions");
}
Check(items.Select(s=>s.ShortCode).Distinct().Count()==items.Count,"Unique labels");
Check(items.Select(s=>string.Join(" ",s.Args)).Distinct().Count()==items.Count,"Distinct arguments");
foreach(var item in items)
{
    Check(item.Args.Length>0 && item.Args.All(x=>!string.IsNullOrWhiteSpace(x)),item.Name);
    Check(item.Args.Any(a=>a.Contains("ipset-telegram.txt")), "Telegram list");
}
StrategyTestResult Result(int i,int passes,int latency,bool crashed=false) =>
    new(items[i],crashed,Enumerable.Range(0,4).Select(n=>new ProbeResult("test",n<passes,latency)).ToList());
Check(StrategyTester.PickBest([Result(0,3,1), Result(1,4,150), Result(2,4,110),Result(3,4,3,true)])?.Strategy==items[2],"ranking");
Check(StrategyTester.PickBest([Result(0,0,1),Result(1,4,1,true)])==null,"no eligible strategy");
Check(StrategyTester.AcceptStatus("YT",HttpStatusCode.OK) && !StrategyTester.AcceptStatus("YT",HttpStatusCode.NoContent),"YouTube page probe");
StrategyTestResult RunCase(int index, int yt, int image, int discord, int x) =>
    new(items[index],false,[new("YT",yt>0,yt),new("YT-Img",image>0,image),new("Discord",discord>0,discord),new("X",x>0,x)]);
var basisTest = RunCase(0,120,125,155,130);
var five = RunCase(0,120,125,155,130);
five.Probes.Add(new("DC-CDN",true,165));
var cdnOnly = RunCase(1,0,0,0,0);
cdnOnly.Probes.Add(new("DC-CDN",true,50));
Check(StrategyTester.TargetCount==5 && five.TotalCount==5 && five.PassedCount==5,"five targets");
{
    var all = items.Select(s => new StrategyTestResult(s, false, [..five.Probes])).ToArray();
    DnsAdvice Summary(bool fallback = false, bool fake = false) => DnsAdvice.Evaluate(all, fallback, fake);
    Check(!Summary().Suggest && Summary(true).Suggest, "DNS fallback alone, no hint for clean benchmarks");
    for (int i = 0; i < 6; i++) all[i].Probes[0] = new("YT", true, 100, "timeout", true);
    Check(!Summary().Suggest, "six out of thirteen do not suggest changing DNS");
    all[6].Probes[1] = new("YT-Img", false, 0, "HTTP 429");
    Check(!Summary().Suggest, "rate limiting should not prompt DNS changes");
    all[6].Probes[1] = new("YT-Img", false, 0, "timeout");
    all[6].Probes[3] = new("X", false, 0, "timeout");
    Check(Summary() is { Suggest:true, Unstable:7, Total:13 }, "count each affected strategy only once");
    Check(!Summary(true,true).Suggest, "do not suggest changing DNS when a virtual DNS is detected");
    var personal = StrategyStore.Restore(new("V1","V1","V1","V1","V1","V1"),items)!;
    var other = new[] { all[0] with { EngineCrashed=true }, all[1] with {Strategy=personal}, all[2] with {Probes=[]} };
    Check(DnsAdvice.Evaluate(other,false,false) is {Total:0,Suggest:false}, "ignore engine failures, A1 and unfinished results");
}
Check(StrategyTester.PickBest([cdnOnly])==null,"CDN alone is not enough");
var combinedPlan=StrategyTester.PlanFor([five,cdnOnly])!;
Check(combinedPlan.Cdn=="V2" && combinedPlan.Discord=="V1","CDN ranked independently");
Check(StrategyStore.Restore(combinedPlan,items)!.Args.Contains("--hostlist-domains=cdn.discordapp.com"),"CDN rule");
Check(StrategyStore.Restore(combinedPlan with {Cdn=null},items)!=null,"legacy adaptive plan");
Check(ServiceStatus.FromProbe(new("YT-Img",true,4)).Label=="Превью YT","YT preview label");
var shared = RunCase(1,60,220,70,200);
shared.Probes.Add(new("DC-CDN",true,200));
Check(StrategyTester.PlanFor([five,shared]) is {Youtube:"V2",Discord:"V2",Preview:"V1",Cdn:"V1",X:"V1"},"same source wins YouTube and Discord");
var sweep = RunCase(2,50,45,60,55);
sweep.Probes.Add(new("DC-CDN", true,50));
var allOne = StrategyTester.PlanFor([five,shared,sweep]);
Check(allOne == new AdaptivePlan("V3","V3","V3","V3","V3","V3"),"all five can use one source");
Check(StrategyStore.Restore(allOne,items)?.Plan == allOne,"restore shared source plan");
Check(StrategyTester.PlanFor([new(StrategyStore.Restore(allOne,items)!,false,five.Probes)])==null,"no recursive Adaptive");
Check(ZapretRunner.DllInitializationFailed == -1073741502,"Windows DLL initialization exit code");
using(var cancelledRunner = new ZapretRunner())
{
    try { await cancelledRunner.StartForTestAsync(new StrategyItem(), false, false, new CancellationToken(true)); Check(false,"expected cancellation"); }
    catch(OperationCanceledException) { Check(!cancelledRunner.IsRunning,"cancelled before launch"); }
}
string[] Sections(string code) => string.Join(" ",items.Single(x=>x.ShortCode==code).Args).Split(" --new ");
string TelegramTls(string code) => Sections(code).Single(s => s.Contains("Telegram TLS"));
Check(TelegramTls("C1")==TelegramTls("V1") && TelegramTls("L3")==TelegramTls("V1"), "shared Telegram rule retained");
IEnumerable<string> SiteRules(string code) => Sections(code).Where(s => !s.Contains("Telegram TLS")).SelectMany(s => s.Split(' '));
Check(SiteRules("L3").All(a=>!a.Contains("repeats=")||a.Contains("repeats=1")),"Lite limits repeats");
Check(!SiteRules("C1").Any(a=>a.Contains("disorder")||a.Contains("tcp_md5")||a.Contains("ip_ttl=")),"compatibility");
Check(items.Single(x=>x.ShortCode=="D1").Args.Any(a=>a.Contains("ip6_autottl")&&a.Contains("ip_autottl")),"dual stack");
Check(StrategyTester.FamilySummary(new("YT-Img",true,15),new("YT-Img",false,0)).Contains("IPv6 — нет ответа"),"IPv4 only");
foreach (var code in new[]{"L2","M2"})
{
    var expected = Sections(code).Single(s => s.Contains("Discord CDN"));
    var rebuilt = StrategyStore.Restore(new AdaptivePlan("V1","V1","V1","V1","V1",code), items)!;
    Check(string.Join(" ",rebuilt.Args).Split(" --new ").Single(s => s.Contains("Discord CDN")) == expected,
        "Adaptive preserves tested CDN for " + code);
    Check(Sections(code).Any(s=>s.Contains("X TLS")), "separate X profile " + code);
}
Check(Sections("D1").Any(s=>s.Contains("X TLS")), "dual stack X");
Check(!Sections("L3").Any(s=>s.Contains("Discord CDN")||s.Contains("X TLS")), "Lite keeps repeat limit across services");
Check(StrategyTester.IsSyntheticAddress(IPAddress.Parse("198.18.0.0")) &&
      StrategyTester.IsSyntheticAddress(IPAddress.Parse("198.19.255.255").MapToIPv6()) &&
      !StrategyTester.IsSyntheticAddress(IPAddress.Parse("198.20.0.1")) &&
      !StrategyTester.IsSyntheticAddress(IPAddress.IPv6Loopback), "check DNS diagnostic range");
{
    Check(ProbeDns.ValidHost("www.youtube.com") && !ProbeDns.ValidHost("bad host") && !ProbeDns.ValidHost("..a"), "DNS host validation");
    Check(ProbeDns.AllSinkhole([IPAddress.Any]) && !ProbeDns.AllSinkhole([IPAddress.Parse("142.251.152.4")]), "sinkhole check");
    var q = ProbeDns.BuildDnsQuery("www.youtube.com", 0xBEEF);
    Check(q.Length > 20 && q[0] == 0xBE && q[1] == 0xEF, "DNS query header");
    // Synthesize valid response with 1 private IP (must be dropped) + 1 public IP (must be kept).
    using var resp = new MemoryStream();
    resp.Write([0xBE, 0xEF, 0x81, 0x80, 0x00, 0x01, 0x00, 0x02, 0x00, 0x00, 0x00, 0x00]);
    resp.Write(q, 12, q.Length - 12);
    resp.Write([0xC0, 0x0C, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x3C, 0x00, 0x04, 127, 0, 0, 1]);
    resp.Write([0xC0, 0x0C, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x3C, 0x00, 0x04, 142, 251, 152, 4]);
    var parsed = ProbeDns.ParseDnsARecords(resp.ToArray(), 0xBEEF);
    Check(parsed.SequenceEqual([IPAddress.Parse("142.251.152.4")]), "DNS A parser filters private IPs");
    Check(ProbeDns.ParseDnsARecords(resp.ToArray(), 0xCAFE).Length == 0, "DNS rejects mismatched txid");
    var nx = resp.ToArray(); nx[3] = 0x83;
    Check(ProbeDns.ParseDnsARecords(nx, 0xBEEF).Length == 0, "DNS rejects NXDOMAIN");
    var doh = ProbeDns.ParseDohJson("""{"Status":0,"Answer":[{"type":5,"data":"alias.google.com."},{"type":1,"data":"127.0.0.1"},{"type":1,"data":"142.251.153.4"}]}""");
    Check(doh.SequenceEqual([IPAddress.Parse("142.251.153.4")]), "DoH parser keeps only public A records");
    Check(ProbeDns.ParseDohJson("""{"Status":3,"Answer":[{"type":1,"data":"142.251.153.4"}]}""").Length == 0, "DoH rejects NXDOMAIN");
    ProbeDns.ClearCache();
    int fbCalls = 0;
    var resolved1 = await ProbeDns.ResolveWithStatusAsync("www.youtube.com", CancellationToken.None,
        (_, _) => throw new SocketException((int)SocketError.HostNotFound),
        (_, _) => { fbCalls++; return Task.FromResult(new[] { IPAddress.Parse("142.251.154.4") }); });
    var resolved2 = await ProbeDns.ResolveWithStatusAsync("www.youtube.com", CancellationToken.None,
        (_, _) => throw new SocketException((int)SocketError.HostNotFound),
        (_, _) => { fbCalls++; return Task.FromResult(new[] { IPAddress.Parse("142.251.155.4") }); });
    Check(resolved1.UsedFallback && resolved2.UsedFallback && fbCalls == 1 &&
          resolved2.Addresses.SequenceEqual([IPAddress.Parse("142.251.154.4")]), "fallback DNS caches during benchmark");
    ProbeDns.ClearCache();
    var native = await ProbeDns.ResolveWithStatusAsync("www.youtube.com", CancellationToken.None,
        (_, _) => Task.FromResult(new[] { IPAddress.Parse("142.251.150.4") }),
        (_, _) => throw new Exception("must not call fallback"));
    Check(!native.UsedFallback && native.Addresses.SequenceEqual([IPAddress.Parse("142.251.150.4")]), "native DNS preferred when healthy");
}
await DnsPickerFixtures.Run(Check);
foreach (string invalid in new[]{ "", "8.8", "8.008.8.8", "1234", "0x08080808", "::1", "::ffff:8.8.8.8",
    "0.0.0.0", "224.0.0.1", "127.0.0.1", "169.254.0.1", "198.19.0.6", "255.255.255.255", "8.8.8.8:53",
    "8.8.8.8 ", "1.1.1.1,8.8.8.8", "8.8.8.8\0", "https://host/", "dns.example" })
    Check(DnsCatalog.Custom(invalid)==null && DnsCatalog.Find("ip:"+invalid)==null,"invalid custom DNS");
foreach (string input in new[]{"192.168.1.1","10.1.2.3","172.22.0.1","94.140.14.14"})
{
    var custom = DnsCatalog.Custom(input)!;
    Check(custom.Custom && custom.Address(true)==input && !custom.UseHttps(true) &&
        custom == DnsCatalog.Find(custom.Id), "custom DNS address and wire format");
}
{
    var mixedDnsReply = new[] { IPAddress.Parse("198.19.0.10"), IPAddress.Parse("142.250.180.14") };
    var hosts = new System.Collections.Concurrent.ConcurrentBag<string>();
    Check(!await DnsCheck.VerifySystemAsync(default, ["discord.com","not-a-probe.local"], (host, _) =>
    {
        hosts.Add(host);
        return Task.FromResult(host == "discord.com" ? mixedDnsReply : mixedDnsReply[1..]);
    }), "DNS rollback on a mixed answer for the previously failing service");
    Check(hosts.Contains("www.youtube.com") && hosts.Count(h => h == "discord.com")==3 &&
          !hosts.Contains("not-a-probe.local"), "post-switch checks stay on fixed targets");
    Check(await DnsCheck.VerifySystemAsync(default, ["x.com"], (_, _) => Task.FromResult(mixedDnsReply[1..])),
          "verified all previously failing services");
}
var shaky = RunCase(3,5,0,0,0);
shaky.Probes[0]=shaky.Probes[0] with {Unstable=true};
var plan = StrategyTester.PlanFor([basisTest, RunCase(1,60,0,0,0), RunCase(6,0,54,49,0),
    RunCase(4,0,0,0,55),shaky, RunCase(8,1,1,1,1) with {EngineCrashed=true}]);
Check(plan==new AdaptivePlan("V1","V2","M1","M1","V5","V1"),"independent stable sources");
Check(StrategyTester.PlanFor([RunCase(0,0,1,0,0)])==null,"no plan for preview alone");
Check(StrategyTester.PlanFor([RunCase(2,80,0,0,0)])==new AdaptivePlan("V3","V3","V3","V3","V3","V3"),"missing service uses base");
var adaptive = StrategyStore.Restore(plan,items)!;
Check(adaptive.IsPersonal && adaptive.Args.Contains("--blob=zero4:0x00000000") && adaptive.Args.Any(a=>a.StartsWith("--wf-tcp-in=")),"merged dependencies");
var blocks=string.Join(" ",adaptive.Args).Split(" --new ");
Check(blocks.Single(b=>b.Contains("YT-Media")).Contains("--in-range") &&
      !blocks.Single(b=>b.Contains("Youtube")).Contains("--in-range"),"separate capture ranges");
Check(blocks.Single(b=>b.Contains("Discord TLS")).Contains("--in-range") &&
      blocks.Single(b=>b.Contains("X TLS")).Contains("tcp_md5"),"effective per-site rules");
Check(StrategyStore.Restore(plan! with { X="--invalid" },items)==null,"unknown source");
Check(StrategyStore.Restore(plan! with { X=null! },items)==null,"missing source");
var savedPlan=JsonSerializer.Serialize(new AppSettings {Adaptive=plan,LastStrategyName=adaptive.Name});
Check(!savedPlan.Contains("--lua") && StrategyStore.Restore(JsonSerializer.Deserialize<AppSettings>(savedPlan)!.Adaptive,items)!.Args.SequenceEqual(adaptive.Args),"rebuild from IDs");
Check(!StrategyTester.PreservesCoverage(shaky,RunCase(0,30,0,0,0)),"reject unstable result");
Check(!StrategyTester.PreservesCoverage(RunCase(3,1,0,1,1),basisTest),"reject lost service");
Check(!StrategyTester.PreservesCoverage(basisTest with {EngineCrashed=true},basisTest),"reject crash");
Check(StrategyTester.PreservesCoverage(basisTest,shaky),"confirmed coverage");
using (var runner = new ZapretRunner())
{
    foreach (var item in items.Append(adaptive))
    {
        foreach (bool game in new[] {true,false})
        foreach (bool tg in new[] {true,false})
        {
            string cmd = runner.ResolvePlaceholders(string.Join(" ",item.Args),game,tg);
            string id = $"{item.ShortCode} game={game} tg={tg}";
            Check(!cmd.Contains('{') && !cmd.Contains(",12,") && !cmd.Contains(",13,") &&
                  !cmd.Contains(",12 ") && !cmd.Contains(",13 ") && !cmd.Contains(", "), id + " valid ports");
            Check(cmd.Contains("GameFilter TCP")==game && cmd.Contains("GameFilter UDP")==game &&
                  cmd.Contains("1024-65535")==game, id + " GameFilter");
            Check(cmd.Contains("Telegram Voice")==tg && cmd.Contains("596-599,1400,3478")==tg &&
                  cmd.Contains("TG WS Direct"), id + " Telegram");
            var rules=cmd.Split(" --new ");
            Check(rules.Where(rule=>rule.Contains("--hostlist-domains=")).All(rule=>rule.Contains("--import=h")),id + " exclusions");
        }
    }
}
Check(!items.Single(x=>x.ShortCode=="M2").Args.Any(a=>a.Contains("syndata")||a.Contains("wssize")||a.Contains("wf-tcp-in")),"M2 handshake");
var mixed=Result(0,4,50);
mixed.Probes[1]=mixed.Probes[1] with { Unstable=true };
Check(StrategyTester.PickBest([mixed,Result(1,4,150)])?.Strategy==items[1],"stability before speed");
Check(StrategyTester.PickBest([new(items[0],false,[new("YT-Img",true,1)])])==null,"preview alone");
Check(!StrategyTester.AcceptStatus("X",HttpStatusCode.Redirect),"no redirect as success");
async Task<ProbeResult> Simulate(string target,params HttpResponseMessage[] replies)
{
    using var client=new HttpClient(new SequenceHandler(replies));
    return await StrategyTester.ProbeTwiceAsync(client,new(target,"https://example.invalid/"),default);
}
HttpResponseMessage Html() => new(HttpStatusCode.OK) { Content = new StringContent("<html>error</html>",Encoding.UTF8,"text/html") };
HttpResponseMessage Gateway() => new(HttpStatusCode.OK) { Content = new StringContent("{\"url\":\"wss://gateway.discord.gg\"}",Encoding.UTF8,"application/json") };
Check(!(await Simulate("YT-Img",Html(),Html())).Success,"block page instead of image");
Check(!(await Simulate("Discord",Html(),Html())).Success,"block page instead of JSON");
byte[] avatarPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
HttpResponseMessage Avatar() => new(HttpStatusCode.OK) { Content = new ByteArrayContent(avatarPng) { Headers = { ContentType = new("image/png") } } };
Check((await Simulate("DC-CDN",Avatar(),Avatar())).Success,"Discord PNG");
Check(!(await Simulate("DC-CDN",Html(),Html())).Success,"reject CDN block page");
using(var stableClient = new HttpClient(new SequenceHandler([Gateway(),Gateway(),Html()])))
{
    var confirmed = await StrategyTester.ConfirmStableAsync(stableClient,new("Discord","https://example.invalid"),default);
    Check(confirmed is {Success:true,Unstable:true,TwoOfThree:true} && ServiceStatus.FromProbe(confirmed).Hint.Contains("2 из 3"),"Stable third failure");
}
using(var stableClient = new HttpClient(new SequenceHandler([Gateway(),Gateway(),Gateway()])))
    Check(await StrategyTester.ConfirmStableAsync(stableClient,new("Discord","https://example.invalid"),default) is { Success:true,Unstable:false }, "Stable confirmed");
ProbeResult Dc(int ms) => new("Discord",true,ms);
Check(!StrategyTester.LargeSpread(50,149) && !StrategyTester.LargeSpread(250,400)
    && StrategyTester.LargeSpread(200,100),"absolute and relative retry thresholds");
Check(StrategyTester.Aggregate(Dc(86),Dc(89)).LatencyMs==88,"two-sample median rounding");
var spike45=StrategyTester.Aggregate(Dc(772),Dc(70),Dc(88));
Check(spike45 is {LatencyMs:88,Unstable:true,ThreeSucceeded:true,Success:true}
    && ServiceStatus.FromProbe(spike45).Hint.Contains("3/3"),"spike is not a failed attempt");
Check(StrategyTester.Aggregate(Dc(88),Dc(772),Dc(70))==spike45
    && StrategyTester.Aggregate(Dc(70),Dc(88),Dc(772))==spike45,"median independent of order");
var jitter45=RunCase(1,0,0,0,0);
jitter45.Probes.RemoveAll(p=>p.ShortName=="Discord");
jitter45.Probes.Add(spike45);
Check(StrategyTester.PlanFor([five,jitter45])!.Discord=="V1","consistent replies before latency");
var dropped45=RunCase(2,0,0,0,0);
dropped45.Probes.RemoveAll(p=>p.ShortName=="Discord");
dropped45.Probes.Add(Dc(35) with {Unstable=true});
Check(StrategyTester.PlanFor([dropped45,jitter45])!.Discord=="V2","jitter before missing responses");
Check(!StrategyTester.PreservesCoverage(dropped45,jitter45),"don't replace jitter with failure");
using(var delayed45=new HttpClient(new DelayedGateway45([Gateway(),Gateway(),Gateway()])))
    Check((await StrategyTester.ProbeTwiceAsync(delayed45,new("Discord","https://example.invalid"),default))
        is {ThreeSucceeded:true,Unstable:true},"automatic third sample");
using(var delayedS1=new HttpClient(new DelayedGateway45([Gateway(),Gateway(),Gateway()])))
    Check((await StrategyTester.ConfirmStableAsync(delayedS1,new("Discord","https://example.invalid"),default))
        is {ThreeSucceeded:true,Unstable:true},"S1 capped at three");
Check((await Simulate("Discord",new HttpResponseMessage(HttpStatusCode.TooManyRequests))).Error!.StartsWith("HTTP 429"),"no retry on rate limit");
var partial=await Simulate("Discord",Html(),Gateway());
Check(partial is { Success:true,Unstable:true } && ServiceStatus.FromProbe(partial).Hint.Contains("1 из 2"),"one transient failure");
Check(!(await Simulate("X",Html(),Html())).Success,"X block page");
HttpResponseMessage Page(string html) => new(HttpStatusCode.OK) { Content = new StringContent(html,Encoding.UTF8,"text/html") };
string WebPage(string marker, int size) => ("<!doctype html><html><script>"+marker+"</script>").PadRight(size-7)+"</html>";
string youtube = WebPage("ytcfg.set({})",300000);
string twitter = WebPage("https://abs.twimg.com/a",8192);
Check(StrategyTester.TransferTargets.Single(t=>t.ShortName=="YT-Img").Url.EndsWith("/sddefault.jpg",StringComparison.Ordinal),"YT-Img crosses 16 KB cutoff");
Check(StrategyTester.BodyLimit("YT","text/html")==262144 && StrategyTester.BodyLimit("X","text/html")==98304,"HTML limits cross 16 KB wire cutoff");
Check((await Simulate("X",Page(twitter),Page(twitter))).Success,"X marker");
Check(!(await Simulate("X",Page("abs.twimg.com/b"),Page("abs.twimg.com/b"))).Success,"short X marker");
Check((await Simulate("YT",Page(youtube),Page(youtube))).Success,"YT normal response");
Check(!(await Simulate("YT",Html(),Html())).Success,"YT block page");
async Task TestPrefix(string body, bool valid, int expectedBytes)
{
    using var stream = new MemoryStream(Encoding.UTF8.GetBytes(body));
    bool ok = await StrategyTester.ReadValidContentAsync(stream,"YT","text/html",default);
    Check(ok==valid && stream.Position==expectedBytes, $"HTML probe reads {expectedBytes} bytes, valid={valid}");
}
await TestPrefix(youtube,true,262144);
await TestPrefix(WebPage("ytcfg.set({})",32768),true,32768);
await TestPrefix(WebPage(new string(' ',18000)+"ytcfg.set({})",21000),true,21000);
await TestPrefix(WebPage("Access denied",270000),false,262144);
await TestPrefix(WebPage("ytimg.com/placeholder",262144),false,262144);
await TestPrefix(youtube[..16384],false,16384);
await TestPrefix("<html>ytcfg</html>",false,18);
await TestPrefix("error",false,5);
await TestPrefix("",false,0);
foreach(int cutoff in new[]{0,16384,32768,49152,131072})
{
    using var stalled = new IncompleteBody(Encoding.UTF8.GetBytes(youtube[..cutoff]));
    using var limit = new CancellationTokenSource(1500);
    var reading=StrategyTester.ReadValidContentAsync(stalled,"YT","text/html",limit.Token);
    Check(stalled.Waiting && !reading.IsCompleted,"must wait for more data at "+cutoff);
    limit.Cancel();
    try { await reading; Check(false,"stalled response cannot succeed"); }
    catch(OperationCanceledException) { Check(true,"stall cancelled at "+cutoff); }
}
{
    var hello = BrowserTlsProbe.BuildClientHello("www.youtube.com");
    Check(hello.Length == BrowserTlsProbe.ClientHelloSize && hello[0] == 0x16 && hello[1] == 0x03 && hello[2] == 0x01 && hello[5] == 0x01,
        "2-segment TLS 1.3 ClientHello framing");
    Check(Encoding.ASCII.GetString(hello).Contains("www.youtube.com", StringComparison.Ordinal), "TLS ClientHello carries SNI");
    var validSh = new byte[127];
    validSh[0] = 0x16; validSh[1] = 0x03; validSh[2] = 0x03; validSh[3] = 0x00; validSh[4] = 122; validSh[5] = 0x02;
    Check(BrowserTlsProbe.ParseServerReply(validSh).Ok, "accept valid ServerHello");
    var tinySh = new byte[] { 0x16, 0x03, 0x03, 0x00, 10, 0x02, 0x00 };
    Check(!BrowserTlsProbe.ParseServerReply(tinySh).Ok, "reject truncated ServerHello");
    var alert = new byte[] { 0x15, 0x03, 0x03, 0x00, 0x02, 0x02, 40 };
    Check(BrowserTlsProbe.ParseServerReply(alert) is { Ok: false, Error: "TLS Alert 40" }, "parse TLS Alert code");
    Check(BrowserTlsProbe.ParseServerReply([]) is { Ok: false, Error: "EOF" }, "parse TLS EOF");
    Check(!BrowserTlsProbe.ParseServerReply("HTTP/1.1 400"u8).Ok, "reject non-TLS reply");

    async Task<(ProbeResult Res, int ReceivedBytes)> LocalTlsCase(byte[] replyBytes)
    {
        using var srv = new TcpListener(IPAddress.Loopback, 0);
        srv.Start();
        int port = ((IPEndPoint)srv.LocalEndpoint).Port;
        int got = 0;
        var accept = Task.Run(async () =>
        {
            using var peer = await srv.AcceptTcpClientAsync();
            var ns = peer.GetStream();
            var buf = new byte[2048];
            while (got < BrowserTlsProbe.ClientHelloSize)
            {
                int n = await ns.ReadAsync(buf.AsMemory(got));
                if (n == 0) break;
                got += n;
            }
            if (replyBytes.Length > 0) await ns.WriteAsync(replyBytes);
        });
        using var cts = new CancellationTokenSource(3000);
        var res = await BrowserTlsProbe.ProbeEndpointAsync("YT", "www.youtube.com", [IPAddress.Loopback], port, cts.Token);
        await accept.WaitAsync(cts.Token);
        return (res, got);
    }
    var okTls = await LocalTlsCase(validSh);
    Check(okTls.Res.Success && okTls.ReceivedBytes == BrowserTlsProbe.ClientHelloSize, "loopback 2-segment ClientHello succeeds");
    var alertTls = await LocalTlsCase(alert);
    Check(!alertTls.Res.Success && alertTls.Res.Error == "TLS Alert 40", "loopback TLS Alert fails probe");
    var eofTls = await LocalTlsCase([]);
    Check(!eofTls.Res.Success && eofTls.Res.Error == "EOF", "loopback EOF fails probe");

    var httpOk = new ProbeResult("YT", true, 90) { ThreeSucceeded = true };
    var tlsOk = new ProbeResult("YT", true, 40);
    var tlsFail = new ProbeResult("YT", false, 0, "тайм-аут");
    var tlsWarn = new ProbeResult("YT", true, 45, "тайм-аут", Unstable: true);
    Check(StrategyTester.CombineWithTls(httpOk, ("TLS 1.3 (2-seg)", tlsOk)) == httpOk, "HTTP+TLS pass");
    Check(StrategyTester.CombineWithTls(httpOk, ("TLS 1.3 (2-seg)", tlsOk), ("googlevideo.com TLS", tlsFail))
        is { Success: false, Error: "googlevideo.com TLS: тайм-аут" }, "googlevideo TLS failure fails YT");
    Check(StrategyTester.CombineWithTls(httpOk, ("TLS 1.3 (2-seg)", tlsWarn))
        is { Success: true, Unstable: true, ThreeSucceeded: false }, "unstable TLS downgrades stability");
    var httpFail = new ProbeResult("YT", false, 0, "HTTP 429");
    Check(StrategyTester.CombineWithTls(httpFail, ("TLS 1.3 (2-seg)", tlsFail)) == httpFail, "preserve HTTP error");
}
async Task TestAsset(byte[] bytes,string target,string mime,bool expected)
{
    using var stream = new MemoryStream(bytes);
    Check(await StrategyTester.ReadValidContentAsync(stream,target,mime,default)==expected,target+" "+mime+" "+bytes.Length);
}
byte[] previewJpeg = Convert.FromBase64String("/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjL/wAARCAACAAIDASIAAhEBAxEB/8QAFQABAQAAAAAAAAAAAAAAAAAAAAj/xAAUEAEAAAAAAAAAAAAAAAAAAAAA/8QAFAEBAAAAAAAAAAAAAAAAAAAAAP/EABQRAQAAAAAAAAAAAAAAAAAAAAD/2gAMAwEAAhEDEQA/AJ/AB//Z");
byte[] previewWebP = Convert.FromBase64String("UklGRiQAAABXRUJQVlA4IBgAAAAwAQCdASoCAAIAAUAmJaQAA3AA/v02aAA=");
await TestAsset(previewJpeg,"YT-Img","image/jpeg",true);
await TestAsset(previewJpeg[..^1],"YT-Img","image/jpeg",false);
await TestAsset(previewWebP,"YT-Img","image/webp",true);
await TestAsset(previewWebP[..^1],"YT-Img","image/webp",false);
await TestAsset(avatarPng[..12],"DC-CDN","image/png",false);
await TestAsset(avatarPng[..^1],"DC-CDN","image/png",false);
await TestAsset([..avatarPng,1],"DC-CDN","image/png",false);
await TestAsset(avatarPng,"YT-Img","image/png",true);
await TestAsset(avatarPng,"YT-Img","image/jpeg",false);
await TestAsset([255,216,255],"YT-Img","image/jpeg",false);
await TestAsset(new byte[65537],"DC-CDN","image/png",false);
await TestAsset(Encoding.UTF8.GetBytes("{\"url\":\"wss://other.discord.gg\"}"),"Discord","application/json",false);
await TestAsset(Encoding.UTF8.GetBytes("{\"url\":\"wss://gateway.discord.gg\"}".PadRight(4100)),"Discord","application/json",false);
HttpResponseMessage ShortPng() => new(HttpStatusCode.OK) { Content = new ByteArrayContent(avatarPng[..12]) { Headers = { ContentType = new("image/png") } } };
var broken = RunCase(1,1,1,1,1);
broken.Probes[0] = await Simulate("YT",Page(youtube[..16384]),Page(youtube[..16384]));
broken.Probes.Add(await Simulate("DC-CDN",ShortPng(),ShortPng()));
Check(broken.PassedCount==3 && !StrategyTester.PreservesCoverage(broken,five),"truncated data must not score 5/5");
Check(StrategyTester.PlanFor([broken,five]) is {Youtube:"V1",Cdn:"V1"},"Adaptive ignores truncated responses");
using (var stoppedStream = new MemoryStream(new byte[4096]))
{
    try
    {
        await StrategyTester.ReadValidContentAsync(stoppedStream, "YT", "text/html", new CancellationToken(true));
        Check(false,"probe must stop on cancellation");
    }
    catch(OperationCanceledException) { Check(stoppedStream.Position==0,"probe cancels before first read"); }
}
HttpResponseMessage BadJson() => new(HttpStatusCode.OK) { Content = new StringContent("{}",Encoding.UTF8,"application/json") };
Check(!(await Simulate("Discord",BadJson(),BadJson())).Success,"Discord gateway URL required");
Check(await Simulate("YT",new HttpResponseMessage(HttpStatusCode.NoContent),new HttpResponseMessage(HttpStatusCode.NoContent)) is { Success:false },"204 no longer sufficient");
Check((await Simulate("X",new HttpResponseMessage(HttpStatusCode.TooManyRequests))).Error?.Contains("429")==true,"rate limit not retried");

var pickerRow = new AiServerView(new AiProfiles.Entry {Source=2, Label="🇵🇱 POLAND (WAW-1)   ·   VLESS",Key="vless://private@example.invalid:443?security=reality&type=xhttp"}, 1);
Check(pickerRow.Matches(["польша","Vless","xhttp"]), "match localized country and transport");
Check(pickerRow.Matches(["pl","waw"]), "match country code and title");
Check(!pickerRow.Matches(["private"]) && !pickerRow.Matches(["poland","trojan"]), "filter visible fields only");
pickerRow.SetLatency(90);
Check(pickerRow.LatencyMs==90, "numeric latency");
pickerRow.SetLatency(null,true);
Check(pickerRow.LatencyMs==null, "pending latency");
var traffic = new TrafficHistory();
traffic.Record(0,100,100);
Check(traffic.Window(-60).Length==0,"ignore past traffic");
traffic.Record(1,125100,250100);
traffic.Record(4,1250100,250100);
var rates=traffic.Window(0);
Check(rates.Length==2 && rates[0].Down==1 && rates[0].Up==2,"network rates");
var received=TrafficHistory.Summarize(rates,0,true);
Check(received.Average==2.5 && received.Peak==3 && received.Bytes==1250000,"duration weighted rates");
Check(TrafficHistory.Summarize(rates,2,true).Bytes==750000,"partial range volume");
Check(TrafficHistory.Summarize(rates,0,false).Bytes==250000,"sent volume");
traffic.Record(5,0,0);
traffic.Record(100,99999,0);
Check(traffic.Window(4).Length==0,"counter reset and sleep");
traffic.Record(101,99999,0);
Check(traffic.Window(100).Single().Down==0,"idle connection");
traffic.Record(1002,99999,0);
Check(traffic.Window(0).Length==0,"expire history");

var legacySettings = JsonSerializer.Deserialize<AppSettings>("{\"GameFilterEnabled\":true}")!;
Check(!legacySettings.UseVideoRelay(true,false,false) && !new AppSettings().YouTubeRelayEnabled,"no implicit proxy on upgrade or fresh install");
Check(legacySettings.MinimizeToTray && legacySettings.ShowIntro && legacySettings.BackgroundAlerts &&
      legacySettings.AnimateWaves && legacySettings.Theme == "Sunset", "legacy UI defaults");
foreach (string theme in new[]{"Emerald","Ocean","Lavender","Sunset","unknown"})
{
    var model = new AppSettings { Theme = theme, MinimizeToTray = false, ShowIntro = false,
        BackgroundAlerts = false, AnimateWaves = false, AiNoticeAccepted = true };
    var copy = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(model))!;
    Check(copy.Theme == (theme == "unknown" ? "Sunset" : theme) && !copy.MinimizeToTray &&
          !copy.ShowIntro && !copy.BackgroundAlerts && !copy.AnimateWaves && copy.AiNoticeAccepted, "UI settings " + theme);
}
var oldZoom = JsonSerializer.Deserialize<AppSettings>("{\"InterfaceZoom\":110,\"ShowIntro\":false}")!;
Check(oldZoom.Theme == "Sunset" && !oldZoom.ShowIntro && !JsonSerializer.Serialize(oldZoom).Contains("InterfaceZoom"), "migrate legacy zoom");
Check(!legacySettings.AiAutoConnect && legacySettings.FeedRefreshHours==0 && legacySettings.AiSelectedSites==null,"AI automation defaults");
var autoOptions = new AppSettings { AiAutoConnect=true, AiSelectedSites=["Claude","AI Studio"], FeedRefreshHours=24 };
var autoCopy = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(autoOptions))!;
Check(autoCopy.AiAutoConnect && autoCopy.FeedRefreshHours==24 && autoCopy.AiSelectedSites!.SequenceEqual(autoOptions.AiSelectedSites),"AI preferences roundtrip");
Check(new AppSettings { FeedRefreshHours=168 }.FeedRefreshHours==0,"invalid interval disabled");
legacySettings.YouTubeRelayEnabled = true;
var optedIn = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(legacySettings))!;
Check(optedIn.UseVideoRelay(true,false,false),"persist video relay preference");
Check(!optedIn.UseVideoRelay(false,false,false) && !optedIn.UseVideoRelay(true,true,false) &&
      !optedIn.UseVideoRelay(true,false,true),"relay disabled when idle, testing or exiting");
Check(!AiRouting.Script(["chatgpt.com"],8080).Contains("googlevideo.com"),"AI only keeps native video route");
const string cdn="rr2---sn-c35z.googlevideo.com";
Check(VideoRelay.Destination($"CONNECT {cdn}:443 HTTP/1.1")==cdn,"video authority");
await VideoDnsChecks.Run(Check);
VideoRelayChecks.Run(Check);
await VideoRelayChecks.SampleAsync(Check);
DnsSelectionChecks.Run(Check);
VideoRoutingChecks.Run(Check);
foreach(string host in new[]{"127.0.0.1:443","notgooglevideo.com:443",cdn+":80",cdn+".example.org:443","other@"+cdn+":443","youtube.com:443"})
    Check(VideoRelay.Destination($"CONNECT {host} HTTP/1.1")==null,"reject "+host);
foreach (string ip in new[]{"127.0.0.1","169.254.169.254","10.0.0.1","192.168.1.1","::1","fc00::1","::ffff:127.0.0.1","fe80::1"})
    Check(!VideoRelay.PublicAddress(IPAddress.Parse(ip)), "private endpoint "+ip);
var health=new VideoHealth();
Check(health.Stall(cdn,1000,100)==false && health.Skip(cdn,1010) && health.Skip(cdn,2000),"skip immediate retries across 204 and playback");
Check(!health.Skip("other",2000),"skip only stalled host");
Check(health.Stall("fallback",2400,1050)==null,"never interrupt immediate fallback");
health.Success("fallback",1050,2100);
Check(health.Stall("rr1---sn-c356.googlevideo.com",3500,2500)==false,"next video on another stalling node is not locked out");
Check(health.Stall(cdn,6000,5000)==true && health.Skip(cdn,17000) && !health.Skip(cdn,18500),"repeated stall escalates to 12s cooldown");
Check(!health.Skip(cdn,20000),"automatic expiry");
health.Success(cdn,20100,20200);
Check(health.Stall(cdn,21000,20500)==false,"recovery resets repeat counter");
var outage=new VideoHealth();
for (int i=1; i<=4; i++) Check(outage.Stall($"rr{i}---sn-test.googlevideo.com",10000 + i*100,9000)==false,"track up to 4 active skips");
Check(outage.Stall("rr5---sn-test.googlevideo.com",11000,9000)==null,"cap concurrent skips during full outage");
outage.Reset();
Check(!outage.Skip("rr1---sn-test.googlevideo.com",11500) && outage.Stall("rr5---sn-test.googlevideo.com",11500,11400)==false,"strategy switch resets video health");
var idleWatch=new VideoStart();
Check(!idleWatch.Expire() && !idleWatch.FailPending(),"idle TCP preconnect never arms");
var stalledHs=new VideoStart();
Check(stalledHs.Send(1800) && stalledHs.IsHandshakeArmed && stalledHs.Expire() && !stalledHs.Expire(),"TLS ClientHello stall detected");
var resetHs=new VideoStart();
Check(resetHs.Send(1800) && resetHs.Receive(7)==(false,false) && resetHs.FailPending() && !resetHs.FailPending(),"premature TLS alert/EOF during handshake detected");
var certMismatch=new VideoStart();
Check(certMismatch.Send(1800) && certMismatch.Receive(2800)==(true,false) && !certMismatch.FailPending() && certMismatch.FailPending(fatalTlsAlert:true),"fatal TLS alert after ServerHello detected");
Check(VideoStart.IsFatalTlsAlert([0x15,0x03,0x03,0x00,0x02,0x02,0x28]) &&
      !VideoStart.IsFatalTlsAlert([0x15,0x03,0x03,0x00,0x02,0x01,0x00]) &&
      !VideoStart.IsFatalTlsAlert([0x16,0x03,0x03,0x00,0x7a,0x02,0x00]),"fatal TLS alert detector");
Check(VideoStart.HandshakeBudget(10)==1500 && VideoStart.HandshakeBudget(200)==2400 && VideoStart.HandshakeBudget(900)==4000,"TLS handshake budget");
var watch=new VideoStart();
Check(watch.Send(1800) && watch.IsHandshakeArmed && watch.Receive(203)==(true,false) && !watch.IsHandshakeArmed &&
      !watch.Send(64) && !watch.Expire() && watch.Send(943) && !watch.Send(1956),"TLS 1.3 resumption disarms handshake, post-handshake preconnect safe, arms on request");
Check(watch.Receive(682)==(true,false) && !watch.Expire(),"small 204 or 1KB SABR reply disarms cleanly");
Check(watch.Send(1956) && watch.Receive(16000)==(true,true) && watch.Done && !watch.Expire() && !watch.FailPending(fatalTlsAlert:true),"media stream marks Done");
Check(watch.Send(1960) && watch.Expire() && !watch.Expire(),"reused keep-alive socket catches later video stall");
watch.ReleaseProtection();
Check(watch.Send(1960) && watch.Receive(1087)==(true,false) && !watch.Expire(),"protected fallback resumes cleanly");
bool raceSafe = true;
for (int pass=0; pass<100; pass++)
{
    var edge = new VideoStart();
    edge.Send(1800);
    edge.Receive(3900);
    edge.Send(3100);
    bool expired = false, disarmed = false, streamed = false;
    Parallel.Invoke(() => expired = edge.Expire(), () => (disarmed, streamed) = edge.Receive(20000));
    raceSafe &= streamed && edge.Done && (expired ^ disarmed);
}
Check(raceSafe, "race between timer and first chunk");
Check(VideoStart.Budget(12,21)==1100 && VideoStart.Budget(15,570)==3750 && VideoStart.Budget(10,-1)==3000,"handshake-aware startup");
Check(VideoStart.Budget(400,1100)==4500 && VideoStart.Budget(90,200)==1900,"slow links get more time");
Check(!AiRouting.Script(["chatgpt.com"],8080).Contains("googlevideo"),"no video when stopped");
Check(AiRouting.Script(["chatgpt.com"],8080,9090).Contains("9090; DIRECT"),"video fallback");
using(var relay = new VideoRelay(_=>{}))
using(var limit = new CancellationTokenSource(3000))
{
    using (var local = new TcpClient())
    {
        await local.ConnectAsync(IPAddress.Loopback,relay.Port,limit.Token);
        var pipe = local.GetStream();
        await pipe.WriteAsync("CONNECT example.org:443 HTTP/1.1\r\n\r\n"u8.ToArray(),limit.Token);
        byte[] prefix = new byte[12];
        await pipe.ReadExactlyAsync(prefix,limit.Token);
        Check(Encoding.ASCII.GetString(prefix)=="HTTP/1.1 502","reject non video");
    }
    relay.ResetSession();
    using (var afterReset = new TcpClient())
    {
        await afterReset.ConnectAsync(IPAddress.Loopback,relay.Port,limit.Token);
        var pipe = afterReset.GetStream();
        await pipe.WriteAsync("CONNECT example.org:443 HTTP/1.1\r\n\r\n"u8.ToArray(),limit.Token);
        byte[] prefix = new byte[12];
        await pipe.ReadExactlyAsync(prefix,limit.Token);
        Check(Encoding.ASCII.GetString(prefix)=="HTTP/1.1 502","relay accepts new connections after ResetSession");
    }
}
using var socket=new ClientWebSocket();
var result=await TelegramWsProxy.RaceAsync(3,(i,_)=>Task.FromResult<ClientWebSocket?>(i==1?socket:null),default);
Check(result.Socket==socket && result.Index==1,"WS winner");
var address=IPAddress.Parse("192.0.2.1");
var routes=TelegramWsProxy.Routes(2,[address,address],(address,"web.telegram.org"));
Check(routes[0].Ip.Equals(address)&&routes.Distinct().Count()==routes.Length,"route priority");
using(var stop=new CancellationTokenSource())
{
    stop.Cancel();
    try {await TelegramWsProxy.RaceAsync(1,(_,_)=>Task.FromResult<ClientWebSocket?>(null),stop.Token);throw new Exception("cancel");}
    catch(OperationCanceledException){passed++;}
}
// Drive only the SOCKS greeting over an ephemeral loopback port. No external connection.
using (var bridge = new TelegramWsProxy())
using (var listener = new TcpListener(IPAddress.Loopback, 0))
using (var limit = new CancellationTokenSource(5000))
{
    listener.Start();
    var handle = typeof(TelegramWsProxy).GetMethod("HandleClientAsync", BindingFlags.NonPublic|BindingFlags.Instance)!;
    foreach (byte method in new byte[]{ 0, 2 })
    {
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, limit.Token);
        var accepted = await listener.AcceptTcpClientAsync(limit.Token);
        var session = (Task)handle.Invoke(bridge, new object[]{accepted,limit.Token})!;
        using var stream = client.GetStream();
        await stream.WriteAsync(new byte[]{5,1,method},limit.Token);
        var reply = new byte[2];
        await stream.ReadExactlyAsync(reply,limit.Token);
        Check(reply[0]==5 && reply[1]==(method==0 ? 0 : 255),"SOCKS negotiation");
        client.Close();
        await session.WaitAsync(limit.Token);
    }
}
await AdaptiveChecks.Run(Check);
MigrationChecks.Run(Check);
string root=Directory.CreateTempSubdirectory("ZapretUI-check-").FullName;
try
{
    var file=Path.Combine(root,"synthetic-hosts");
    foreach(string text in new[]{"","plain","a\nb\n","a\r\nb\r\n","\uFEFF# комментарий\r\nlocalhost\n\n","# test\r\n\r\n"})
    {
        File.WriteAllText(file,text);
        var original=File.ReadAllBytes(file);
        Check(AiDesktop.Apply(["chatgpt.com"],file),"add desktop hosts");
        var active=File.ReadAllBytes(file);
        AiDesktop.Apply(["chatgpt.com"],file);
        Check(active.SequenceEqual(File.ReadAllBytes(file)),"desktop hosts idempotent");
        AiDesktop.Clear(file);
        Check(File.ReadAllBytes(file).SequenceEqual(original),"desktop hosts roundtrip");
    }
    File.WriteAllText(file,"# ZapretUI OpenAI desktop v1 BEGIN\nother");
    Reject(()=>AiDesktop.Clear(file),"broken marker");
    File.WriteAllText(file,"192.0.2.1 chatgpt.com");
    Reject(()=>AiDesktop.Apply(["chatgpt.com"],file),"existing host");
    {
        var gem = AiServices.Sites.Single(s=>s.Name=="Gemini");
        var savedSelection=JsonSerializer.Deserialize<AppSettings>("{\"AiSelectedSites\":[\"Gemini\"]}")!;
        Check(savedSelection.AiSelectedSites!.Contains(gem.Name),"Gemini selection key retained");
        var ai = AiServices.DomainsFor([gem]);
        var both = AiServices.DomainsFor([gem,AiServices.Sites.Single(s=>s.Name=="ChatGPT + Codex")]);
        var other = AiServices.DomainsFor(AiServices.Sites.Where(s=>s.Name is "Claude" or "AI Studio").ToArray());
        Check(!AiDesktop.Selected(ai) && !AiDesktop.Listeners(ai).Any(),"Gemini does not require desktop routing");
        Check(!AiDesktop.Selected(other) && !AiDesktop.Listeners(other).Any(),"unrelated services");
        Check(AiDesktop.For(both).Count()==15 && AiDesktop.For(both).SequenceEqual(AiDesktop.For(["chatgpt.com"])),"only OpenAI desktop listeners");
        Check(!ai.Any(d=>d is "google.com" or "googleapis.com" or "oauth2.googleapis.com" or "accounts.google.com" or "businessaicode.googleapis.com"),"no shared sign-in route");
        var script=AiRouting.Script(ai,10809);
        var config=AiServices.Config(AiServices.Parse("trojan://test@vpn.example.invalid:443"),ai,12344,12345);
        using var json = JsonDocument.Parse(config);
        var inbound=json.RootElement.GetProperty("inbounds").EnumerateArray().Where(x=>x.GetProperty("protocol").GetString()=="dokodemo-door").ToArray();
        Check(inbound.Length==0,"Gemini Xray count");
        Check(ai.Length==11 && ai[0]=="gemini.google.com","Gemini web targets and probe");
        foreach(var name in ai)
            Check(script.Contains(name) && config.Contains("domain:"+name),"Gemini PAC and VPN "+name);
        string[] oldApi=["aicode.googleapis.com","daily-cloudcode-pa.googleapis.com","cloudcode-pa.googleapis.com"];
        var allBuiltins=AiServices.DomainsFor(AiServices.Sites);
        foreach(var name in oldApi)
        {
            Check(!allBuiltins.Contains(name) && !script.Contains(name) && !config.Contains(name),"retired VPN target "+name);
            Check(AiTunnel.ObservedRoute("local accepted tcp:example [app-"+name+" -> vpn]",both)==null,"retired route label");
        }
        Check(!AiDesktop.Selected([..ai,..oldApi]),"old domains cannot re-enable desktop integration");
        Check(VpnSites.Routes(ai,[oldApi[0]]).Contains(oldApi[0]),"explicit custom route is preserved");
        var old=Encoding.UTF8.GetBytes("# Тест\r\n192.0.2.2 example.org\n");
        File.WriteAllBytes(file,old);
        Check(!AiDesktop.Apply(ai,file) && File.ReadAllBytes(file).SequenceEqual(old),"Gemini leaves hosts alone");
        const string retiredBlock="\r\n# ZapretUI Antigravity desktop v1 BEGIN\r\n127.74.27.1 aicode.googleapis.com\r\n"+
            "127.74.27.2 daily-cloudcode-pa.googleapis.com\r\n127.74.27.3 cloudcode-pa.googleapis.com\r\n# ZapretUI Antigravity desktop v1 END\r\n";
        File.AppendAllText(file,retiredBlock);
        Check(AiDesktop.Clear(file) && File.ReadAllBytes(file).SequenceEqual(old),"remove legacy hosts block on upgrade");
        Check(AiDesktop.Apply(both,file) && File.ReadAllText(file).Contains("chatgpt.com") &&
            !File.ReadAllText(file).Contains("127.74.27."),"only add OpenAI");
        var withOpenAI=File.ReadAllBytes(file);
        File.AppendAllText(file,retiredBlock);
        Check(AiDesktop.Apply(both,file) && File.ReadAllBytes(file).SequenceEqual(withOpenAI),"keep OpenAI on upgrade");
        Check(AiDesktop.Clear(file) && File.ReadAllBytes(file).SequenceEqual(old),"joint cleanup");
        File.WriteAllText(file,"192.0.2.2 AICODE.GOOGLEAPIS.COM.");
        Check(!AiDesktop.Apply(ai,file) && File.ReadAllText(file)=="192.0.2.2 AICODE.GOOGLEAPIS.COM.","preserve manually added host");
        File.WriteAllText(file,"# ZapretUI Antigravity desktop v1 BEGIN\nother");
        Reject(()=>AiDesktop.Clear(file),"preserve incomplete block");
    }
    string key="trojan://demo@one.invalid:443#First";
    string second="trojan://demo@two.invalid:443#Second";
    var url=AiSubscription.Address("https://example.invalid/list#note");
    Check(url.Fragment=="","fragment");
    Reject(()=>AiSubscription.Address("http://example.invalid/"),"plain HTTP");
    Reject(()=>AiSubscription.Address("https://localhost/a"),"local");
    var encoded=Convert.ToBase64String(Encoding.UTF8.GetBytes(key));
    Check(AiSubscription.Decode(encoded)==key,"base64");
    Check(AiSubscription.Decode(JsonSerializer.Serialize(new[]{key}))==key,"JSON");
    Check(await AiSubscription.LoadAsync(url,default,new FakeHandler(encoded))==key,"mock subscription");
    Reject(()=>AiServices.Parse("trojan://demo@example.invalid:443?allowInsecure=true"),"TLS policy");
    var vless="vless://11111111-2222-4333-8444-555555555555@vpn.example:443?security=tls&type=ws";
    Check(AiServices.Parse(vless).Protocol=="VLESS","VLESS TLS");
    Check(AiServices.Parse("ss://"+Convert.ToBase64String(Encoding.UTF8.GetBytes("aes-256-gcm:demo"))+"@example.invalid:443").Protocol=="Shadowsocks","SS");
    Reject(()=>AiServices.Parse(vless+"&allowInsecure=true"),"TLS disabled");
    Check(AiSubscription.Decode(JsonSerializer.Serialize(new{links=new[]{key,second}}))==key+"\n"+second,"JSON list");
    var db=Path.Combine(root,"profiles");
    var profiles=new AiProfiles(db);
    profiles.Import(key);
    var snapshot=File.ReadAllBytes(db);
    Check(!Encoding.UTF8.GetString(snapshot).Contains(key),"protected storage");
    profiles.Import(key);
    Check(snapshot.SequenceEqual(File.ReadAllBytes(db)),"no redundant profile write");
    var stale=new AiProfiles(db);
    profiles.Sync(url,second);
    Reject(()=>stale.Import(second),"stale writer");
    Reject(()=>profiles.Sync(url,"invalid"),"bad feed");
    Check(new AiProfiles(db).Entries.Count==2,"failed import preserved profiles");
    profiles.RemoveFeed(profiles.SelectedSource);
    Check(profiles.Entries.Single().Key==key && profiles.Selected==0,"feed removal");
    var auto = new AiProfiles(Path.Combine(root,"auto-feeds"));
    auto.Sync(url,key);
    var firstFeed=auto.CurrentFeed!;
    var secondUrl=AiSubscription.Address("https://two.invalid/feed");
    auto.Sync(secondUrl,second);
    var secondFeed=auto.CurrentFeed!;
    Check(auto.DueFeeds(0,DateTimeOffset.UtcNow.AddDays(20)).Length==0,"refresh disabled");
    Check(auto.DueFeeds(1,firstFeed.Updated.AddMinutes(59)).Length==0,"hourly wait");
    Check(auto.DueFeeds(1,secondFeed.Updated.AddHours(1)).Length==2,"hourly eligible");
    Check(auto.DueFeeds(24,secondFeed.Updated.AddHours(23)).Length==0,"daily wait");
    Check(auto.DueFeeds(24,secondFeed.Updated.AddHours(24)).Length==2,"daily eligible");
    Check(auto.TryRefresh(firstFeed,second+"\n"+key) && auto.SelectedSource==secondFeed.Id,"keep other selection");
    Check(!auto.TryRefresh(firstFeed,key),"ignore superseded download");
    Reject(()=>auto.TryRefresh(secondFeed,"invalid"),"bad background response");
    Reject(()=>auto.TryRefresh(secondFeed,key),"missing selected server");
    Check(auto.Entries[auto.Selected].Key==second,"keep selected on failure");
    Check(auto.TryRefresh(secondFeed,key+"\n"+second) && auto.Entries[auto.Selected].Key==second,"selected server moved");
    var deleted=auto.CurrentFeed!;
    auto.RemoveFeed(deleted.Id);
    Check(!auto.TryRefresh(deleted,second),"ignore deleted download");
    using var job=new JobObject();
    var info=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false,CreateNoWindow=true};
    if(Path.GetFileNameWithoutExtension(info.FileName)=="dotnet")info.ArgumentList.Add(typeof(Program).Assembly.Location);
    info.ArgumentList.Add("--wait-for-job");
    using var child=Process.Start(info)!;
    Check(job.AddProcess(child.Handle),"assign job");
    job.Dispose();
    Check(child.WaitForExit(3000),"kill on release");
}
finally
{
    foreach (var name in new[]{"synthetic-hosts","profiles","profiles.lock","auto-feeds","auto-feeds.lock"})File.Delete(Path.Combine(root,name));
    Directory.Delete(root);
}
VpnGroupChecks.Run(Check);
VpnTunnelChecks.Run(Check);
await VpnTunnelChecks.HandoverAsync(Check);
await VpnServerChecks.RunAsync(Check);
await SecurityChecks.Run(Check,Reject,args);
LanguageChecks.Run(Check);
await TransferChecks.Run(Check);
RouteChecks.Run(Check);
await UpdateChecks.Run(Check,args);
Console.WriteLine($"PASS: {passed} checks");
internal static class DnsPickerFixtures
{
    private sealed class WireHandler(string template, byte[] question, HttpResponseMessage result) : HttpMessageHandler
    {
        internal int Count { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Count++;
            var encoded = Convert.ToBase64String(question).TrimEnd('=').Replace('+','-').Replace('/','_');
            if (request.Method != HttpMethod.Get || request.RequestUri?.AbsoluteUri != template + "?dns=" + encoded ||
                !request.Headers.Accept.Any(h => h.MediaType == "application/dns-message"))
                throw new InvalidDataException("unexpected DNS probe");
            return Task.FromResult(result);
        }
    }

    internal static async Task Run(Action<bool,string> check)
    {
        var catalog = DnsCatalog.All;
        check(catalog.Select(p => p.Id).Distinct().Count() == catalog.Count &&
              new[] { "cloudflare", "google", "quad9", "yandex" }.All(id => DnsCatalog.Find(id) != null),
              "DNS catalog contains named providers with unique IDs");
        check(DnsCatalog.Find(null) == null && DnsCatalog.Find("1.1.1.1") == null &&
              DnsCatalog.Find("cloudflare/other") == null, "DNS selector rejects arbitrary addresses and IDs");
        foreach (var p in catalog)
        {
            var uri = new Uri(p.Template);
            check(DnsCatalog.Find(p.Id) == p && p.Address(false) == p.Udp && p.Address(true) == p.HttpsIp &&
                  DnsCheck.Valid(IPAddress.Parse(p.Udp)) && DnsCheck.Valid(IPAddress.Parse(p.HttpsIp)) &&
                  uri.Scheme == "https" && uri.Port == 443 && uri.AbsolutePath == "/dns-query" &&
                  uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "" &&
                  (!IPAddress.TryParse(uri.Host, out var literal) || literal.Equals(IPAddress.Parse(p.HttpsIp))),
                  "DNS public addresses and HTTPS endpoint " + p.Id);
        }

        const string domain = "www.youtube.com";
        var query = ProbeDns.BuildDnsQuery(domain, 0);
        byte[] Answer(params string[] addresses)
        {
            using var packet = new MemoryStream();
            packet.Write([0,0,0x81,0x80,0,1,0,(byte)addresses.Length,0,0,0,0]);
            packet.Write(query.AsSpan(12));
            foreach (var ip in addresses)
            {
                packet.Write([0xc0,12,0,1,0,1,0,0,0,60,0,4]);
                packet.Write(IPAddress.Parse(ip).GetAddressBytes());
            }
            return packet.ToArray();
        }
        const string answerIp = "142.251.152.4";
        var valid = Answer(answerIp);
        check(ProbeDns.ParseCheckedAnswer(valid,query,0).SequenceEqual([IPAddress.Parse(answerIp)]),
              "DNS strict compressed A answer");
        foreach (var (offset, replacement) in new[] { (1,1), (2,0x01), (2,0x83), (2,0x89), (3,0x83),
                  (5,2), (7,2), (13,120), (query.Length-3,28), (query.Length+11,3) })
        {
            var corrupt = valid.ToArray();
            corrupt[offset] = (byte)replacement;
            check(ProbeDns.ParseCheckedAnswer(corrupt,query,0).Length == 0,
                  $"DNS strict rejects invalid header, question or record {offset}/{replacement}");
        }
        var cut = Answer(answerIp,"8.8.8.8")[..^1];
        check(ProbeDns.ParseCheckedAnswer(cut,query,0).Length == 0 &&
              ProbeDns.ParseCheckedAnswer(valid[..10],query,0).Length == 0,
              "DNS strict never credits partial answer");
        foreach (string ip in new[] { "198.19.0.11", "0.0.0.0", "127.0.0.1", "10.0.0.1", "169.254.0.1" })
            check(ProbeDns.ParseCheckedAnswer(Answer(answerIp,ip),query,0).Length == 0 &&
                  ProbeDns.ParseCheckedAnswer(Answer(ip,answerIp),query,0).Length == 0,
                  "DNS strict rejects mixed answers in either order " + ip);
        // Offset 16 is the valid suffix youtube.com, which does not own the requested record.
        foreach (int pointer in new[] { 0, 16, query.Length, query.Length + 2, 255 })
        {
            var wrongOwner = valid.ToArray();
            wrongOwner[query.Length + 1] = (byte)pointer;
            check(ProbeDns.ParseCheckedAnswer(wrongOwner,query,0).Length == 0,
                  "DNS rejects wrong owner, self, forward or invalid pointer " + pointer);
        }
        // www.youtube.com CNAME cdn.youtube.com. A points back into CNAME RDATA.
        byte[] alias = [..query, 0xc0,12,0,5,0,1,0,0,0,60,0,6,3,99,100,110,0xc0,16,
                        0xc0,(byte)(query.Length + 12),..valid[(query.Length + 2)..]];
        alias[2] = 0x81;
        alias[3] = 0x80;
        alias[7] = 2;
        check(ProbeDns.ParseCheckedAnswer(alias,query,0).SequenceEqual([IPAddress.Parse(answerIp)]),
              "DNS follows compressed CNAME chain");
        alias[query.Length + 19] = 12;
        check(ProbeDns.ParseCheckedAnswer(alias,query,0).Length == 0, "DNS A must belong to terminal alias");
        alias[query.Length + 13] = 119;
        alias[query.Length + 14] = 119;
        alias[query.Length + 15] = 119;
        check(ProbeDns.ParseCheckedAnswer(alias,query,0).Length == 0, "DNS self-referential CNAME rejected");

        // Prime the regular resolver with a different answer. Direct probes must
        // neither use this cache nor fall back to it when the tested endpoint fails.
        ProbeDns.ClearCache();
        try
        {
            var cachedIp = IPAddress.Parse("142.251.152.88");
            await ProbeDns.ResolveWithStatusAsync(domain,default,(_,_) => Task.FromResult(Array.Empty<IPAddress>()),
                (_,_) => Task.FromResult(new[] { cachedIp }));
            foreach (var p in catalog)
            {
                foreach (var (status,mime,body,ok) in new[]
                {
                    (200,"application/dns-message",valid,true),
                    (429,"application/dns-message",valid,false),
                    (200,"text/html",valid,false),
                    (200,"application/dns-message",cut,false),
                    (200,"application/dns-message",Answer("198.19.0.13",answerIp),false)
                })
                {
                    using var result = new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent(body) };
                    result.Content.Headers.ContentType = new(mime);
                    var handler = new WireHandler(p.Template,query,result);
                    using var client = new DnsProbeClient(p,true,handler);
                    var ips = await client.QueryAsync(domain,default);
                    check(handler.Count == 1 && (ok ? ips.SequenceEqual([IPAddress.Parse(answerIp)]) : ips.Length == 0),
                          "DNS isolated DoH status, type and wire answer " + p.Id);
                }
            }
            var cached = await ProbeDns.ResolveWithStatusAsync(domain,default,(_,_) => throw new Exception("cache lost"),
                (_,_) => throw new Exception("unexpected DNS fallback"));
            check(cached.UsedFallback && cached.Addresses.SequenceEqual([cachedIp]),"DNS comparison preserves fallback cache");
        }
        finally { ProbeDns.ClearCache(); }

        var hosts = DnsBenchmark.Hosts.ToArray();
        check(hosts.Length == 6 && hosts.Distinct().Count() == hosts.Length && hosts.Contains("googlevideo.com") &&
              StrategyTester.TransferTargets.All(t => hosts.Contains(new Uri(t.Url).Host)) && DnsBenchmark.Attempts == 12,
              "DNS two rounds for all test targets plus video CDN");
        var provider = DnsCatalog.Find("google")!;
        static Task<IPAddress[]> Reply(params IPAddress[] ips) => Task.FromResult(ips);
        IPAddress Address(string host) => IPAddress.Parse("142.251.152." + (10 + Array.IndexOf(hosts,host)));
        Task<DnsScore> Measure(Func<string,Task<IPAddress[]>> fixture) =>
            DnsBenchmark.MeasureAsync(provider, true, default, (host,_) => fixture(host));
        var calls = new List<string>();
        var healthy = await Measure(host => { calls.Add(host); return Reply(Address(host)); });
        check(healthy.Eligible && !healthy.Suspicious && healthy.Covered == 6 && healthy.Replies == 12 &&
              healthy.Missed.Length == 0 && healthy.MedianMs > 0 && healthy.TailMs >= healthy.MedianMs &&
              calls.SequenceEqual(hosts.Concat(hosts)), "DNS two complete independent rounds");
        var system = await DnsBenchmark.MeasureAsync(null, false, default, (host,_) => Reply(Address(host)));
        check(system.Replies == 12 && !system.Eligible && DnsBenchmark.Best([system]) == null,
              "DNS Windows reference cannot be proposed as a provider");

        int failures = 0;
        var once = await Measure(host => host == domain && failures++ == 0 ?
            throw new SocketException((int)SocketError.TimedOut) : Reply(Address(host)));
        check(!once.Eligible && once.Replies == 11 && once.Covered == 6 && once.Missed.SequenceEqual([domain]),
              "DNS one lost reply disqualifies despite full coverage");
        int index = 0;
        var twice = await Measure(host => index++ < 2 ? throw new HttpRequestException() : Reply(Address(host)));
        check(!twice.Eligible && twice.Replies == 10 && twice.Covered == 6 && twice.Missed.Length == 2,
              "DNS two losses with full coverage disqualify");
        var offline = await Measure(_ => throw new OperationCanceledException());
        check(!offline.Eligible && offline.Replies == 0 && offline.Missed.Length == 6 &&
              offline.MedianMs == 0 && offline.TailMs == 0, "DNS no samples cannot win as zero latency");
        var blocked = await Measure(_ => Reply(IPAddress.Parse(answerIp)));
        check(blocked.Suspicious && !blocked.Eligible, "DNS identical public block page on unrelated hosts");
        var mixed = await Measure(host => host == domain ? Reply(Address(host),IPAddress.Loopback) : Reply(Address(host)));
        check(!mixed.Eligible && mixed.Covered == 5 && mixed.Replies == 10 && mixed.Missed.SequenceEqual([domain]),
              "DNS invalid IP invalidates entire sample");
        int syntheticCount = 0;
        var fake = await Measure(host => host == domain && syntheticCount++ == 0 ?
            Reply(Address(host),IPAddress.Parse("198.18.0.42")) : Reply(Address(host)));
        check(!fake.Eligible && fake.Suspicious && fake.Replies == 11, "DNS single synthetic mixed answer disqualifies");

        var fast = once with { MedianMs = 1, TailMs = 1 };
        var reliable = healthy with { MedianMs = 50, TailMs = 150 };
        var spiky = healthy with { MedianMs = 10, TailMs = 300 };
        var tied = reliable with { Provider = DnsCatalog.Find("cloudflare") };
        check(DnsBenchmark.Best([offline,blocked,system,twice,fake]) == null &&
              DnsBenchmark.Best([fast,reliable]) == reliable && DnsBenchmark.Best([spiky,reliable]) == reliable &&
              DnsBenchmark.Best([tied,reliable]) == tied && DnsBenchmark.Best([reliable,tied]) == tied,
              "DNS rank prioritizes completeness then weighted latency and deterministic ID");
        using var cancel = new CancellationTokenSource();
        int started = 0;
        try
        {
            await DnsBenchmark.MeasureAsync(provider,false,cancel.Token,(host,_) =>
            {
                if (++started == 2) cancel.Cancel();
                return Reply(Address(host));
            });
            check(false,"DNS cancellation should propagate");
        }
        catch (OperationCanceledException) { check(started == 2, "DNS cancellation stops at first pair"); }
    }
}

sealed class FakeHandler(string body):HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(body)});
}

sealed class DelayedGateway45(HttpResponseMessage[] replies):HttpMessageHandler
{
    private int index;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
    {
        if(index==0) await Task.Delay(220,ct);
        return replies[index++];
    }
}
sealed class SequenceHandler(HttpResponseMessage[] responses):HttpMessageHandler
{
    private int _i;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct) =>
        Task.FromResult(responses[_i++]);
}

internal sealed class TelegramTestClock : TimeProvider
{
    public long Seconds;
    public override long TimestampFrequency => 1;
    public override long GetTimestamp() => Seconds;
}

sealed class IncompleteBody(byte[] bytes) : MemoryStream(bytes)
{
    public bool Waiting { get; private set; }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default)
    {
        if (Position < Length) return await base.ReadAsync(buffer,token);
        Waiting = true;
        await Task.Delay(Timeout.Infinite,token);
        return 0;
    }
}
