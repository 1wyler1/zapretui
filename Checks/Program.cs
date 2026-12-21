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
    Check(mixedVpn.Contains("domain:example.org") && mixedVpn.Contains("dokodemo-door"),"AI plus custom");
    Check(AiTunnel.ObservedRoute("test accepted //example.org:443 [local -> vpn]",mix)==null,"custom routes not logged");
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
        Check(snapshot.Count==5 && !HealthCheck.Report(snapshot).Contains("private-pac") && !HealthCheck.Report(snapshot).Contains(dir),"local snapshot");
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
        await stream.ReadExactlyAsync(new byte[10],ct);
        await stream.WriteAsync(new byte[64],ct);
        using var remote=await destination.AcceptTcpClientAsync(ct);
        var bytes=new byte[64];
        await remote.GetStream().ReadExactlyAsync(bytes,ct);
        Check(bytes.All(x=>x==0),"direct transfer");
        remote.Close(); client.Close();
        await session.WaitAsync(ct);
    }
    Check(logs.Count==1 && logs.Single().Contains("прямой TCP") && !logs.Single().Contains("127.0.0.1"),"direct notification once");
}
var items = StrategyStore.Load();
Check(items.Count==13,"Strategy count");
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
    try { await cancelledRunner.StartForTestAsync([], false, false, new CancellationToken(true)); Check(false,"expected cancellation"); }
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
HttpResponseMessage Avatar() => new(HttpStatusCode.OK) { Content = new ByteArrayContent([137,80,78,71,13,10,26,10,0,0,0,13]) { Headers = { ContentType = new("image/png") } } };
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
Check((await Simulate("X",Page("<script src='https://abs.twimg.com/a'>"),Page("abs.twimg.com/b"))).Success,"X marker");
Check((await Simulate("YT",Page("<script>ytcfg.set("),Page("i.ytimg.com/img"))).Success,"YT markers");
Check(!(await Simulate("YT",Html(),Html())).Success,"YT block page");
async Task TestPrefix(string body, bool valid, int expectedBytes)
{
    using var stream = new MemoryStream(Encoding.UTF8.GetBytes(body));
    bool ok = await StrategyTester.ReadValidContentAsync(stream,"YT","text/html",default);
    Check(ok==valid && stream.Position==expectedBytes, $"HTML probe reads {expectedBytes} bytes, valid={valid}");
}
await TestPrefix("YTCFG"+new string('a',20000), true, 4096);
await TestPrefix(new string('a',4094)+"ytcfg"+new string('b',9000), true, 8192);
await TestPrefix(new string('a',16379)+"ytcfg", true, 16384);
await TestPrefix(new string('a',16380)+"ytcfg", false, 16384);
await TestPrefix("error",false,5);
await TestPrefix("",false,0);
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
foreach(string host in new[]{"127.0.0.1:443","notgooglevideo.com:443",cdn+":80",cdn+".example.org:443","other@"+cdn+":443","youtube.com:443"})
    Check(VideoRelay.Destination($"CONNECT {host} HTTP/1.1")==null,"reject "+host);
foreach (string ip in new[]{"127.0.0.1","169.254.169.254","10.0.0.1","192.168.1.1","::1","fc00::1","::ffff:127.0.0.1","fe80::1"})
    Check(!VideoRelay.PublicAddress(IPAddress.Parse(ip)), "private endpoint "+ip);
var health=new VideoHealth();
Check(health.Stall(cdn,1)==false&&health.Skip(cdn,2)&&!health.Skip(cdn,3),"skip immediate retry once");
Check(health.Stall(cdn,5000)==true&&health.Skip(cdn,6000)&&!health.Skip("other",6001),"single host cooldown");
Check(health.Stall("alternative",7000)==null&&health.Stall(cdn,8500)==null,"never interrupt fallback");
Check(!health.Skip(cdn,50001),"automatic expiry");
health.Stall(cdn,51000);health.Success(cdn,51010,51020);Check(health.Stall(cdn,51500)==false,"reset after recovery");
var watch=new VideoStart();
Check(!watch.Send(2000)&&!watch.Expire(),"preconnect safe");
Check(!watch.Receive(4300)&&!watch.Send(80)&&watch.Send(1900)&&!watch.Send(1900),"arm only once");
Check(watch.Receive(12000)&&!watch.Expire(),"protect established playback");
var stuck=new VideoStart();stuck.Receive(3300);stuck.Send(3000);
Check(stuck.Expire()&&!stuck.Expire(),"expire stalled startup once");
Check(!stuck.Done && !stuck.Send(3000), "late fallback is monitored but not rearmed");
Check(stuck.Receive(12500) && stuck.Done, "late stream clears startup deadline");
Check(!stuck.Expire() && !stuck.Receive(50000), "stream completes once");
bool raceSafe = true;
for (int pass=0; pass<100; pass++)
{
    var edge = new VideoStart();
    edge.Receive(3900);
    edge.Send(3100);
    bool streaming = false;
    Parallel.Invoke(() => edge.Expire(), () => streaming=edge.Receive(20000));
    raceSafe &= streaming && edge.Done && !edge.Expire();
}
Check(raceSafe, "race between timer and first chunk");
Check(VideoStart.Budget(12,21)==1000 && VideoStart.Budget(15,570)==2980 && VideoStart.Budget(10,-1)==3000,"handshake-aware startup");
var learned=new VideoHealth();
learned.Stall("first",100);
learned.Success("unrelated",50,200);
Check(!learned.Skip("first",1250),"ignore pre-existing stream");
learned.Success("second",1300,1450);
Check(learned.Skip("first",1600)&&!learned.Skip("second",1600),"recent fallback");
Check(!learned.Skip("first",1700),"bounded skips");
learned.Success("second",1400,2250);
Check(!learned.Skip("first",2400),"no extending cooldown");
Check(learned.Stall("third",5300,4800)==null,"late retry timer stays protected");
Check(learned.Stall("third",6300,5300)==false,"new slow server after successful fallback");
Check(VideoStart.Budget(400,1100)==5000 && VideoStart.Budget(90,200)==1500,"slow links get more time");
var backup=new VideoHealth();
backup.Stall("a",900);
Check(backup.Stall("b",2400,950)==null,"backup protected");
Check(!backup.Skip("b",5800)&&backup.Stall("b",5800)==null,"never exclude the alternate");
Check(backup.Stall("b",32000,30900)==false,"fallback protection expires");
Check(!AiRouting.Script(["chatgpt.com"],8080).Contains("googlevideo"),"no video when stopped");
Check(AiRouting.Script(["chatgpt.com"],8080,9090).Contains("9090; DIRECT"),"video fallback");
using(var relay = new VideoRelay(_=>{}))
using(var local = new TcpClient())
using(var limit = new CancellationTokenSource(3000))
{
    await local.ConnectAsync(IPAddress.Loopback,relay.Port,limit.Token);
    var pipe = local.GetStream();
    await pipe.WriteAsync("CONNECT example.org:443 HTTP/1.1\r\n\r\n"u8.ToArray(),limit.Token);
    byte[] prefix = new byte[12];
    await pipe.ReadExactlyAsync(prefix,limit.Token);
    Check(Encoding.ASCII.GetString(prefix)=="HTTP/1.1 502","reject non video");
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
        Check(gem.Label=="Gemini + Antigravity","Gemini selection key retained");
        var ai = AiServices.DomainsFor([gem]);
        var both = AiServices.DomainsFor([gem,AiServices.Sites.Single(s=>s.Name=="ChatGPT + Codex")]);
        var other = AiServices.DomainsFor(AiServices.Sites.Where(s=>s.Name is "Claude" or "AI Studio").ToArray());
        Check(AiDesktop.HasAntigravityProxy(ai,"http://127.0.0.1:53129",null),"user AG proxy");
        Check(AiDesktop.HasAntigravityProxy(both,null,"proxy"),"machine AG proxy");
        Check(!AiDesktop.HasAntigravityProxy(other,"proxy",null),"AG proxy unrelated");
        Check(!AiDesktop.HasAntigravityProxy(ai," ",null),"no AG proxy");
        Check(AiDesktop.Selected(ai) && !AiDesktop.HasOpenAI(ai),"Google independent desktop");
        Check(!AiDesktop.Selected(other) && !AiDesktop.Listeners(other).Any(),"unrelated services");
        Check(AiDesktop.For(ai).Count()==3 && AiDesktop.For(both).Count()==18,"combined desktop listeners");
        Check(!ai.Any(d=>d is "google.com" or "googleapis.com" or "oauth2.googleapis.com" or "accounts.google.com" or "businessaicode.googleapis.com"),"no shared sign-in route");
        var script=AiRouting.Script(ai,10809);
        var config=AiServices.Config(AiServices.Parse("trojan://test@vpn.example.invalid:443"),ai,12344,12345);
        using var json = JsonDocument.Parse(config);
        var inbound=json.RootElement.GetProperty("inbounds").EnumerateArray().Where(x=>x.GetProperty("protocol").GetString()=="dokodemo-door").ToArray();
        Check(inbound.Length==3,"Google Xray count");
        foreach(var t in AiDesktop.Antigravity)
        {
            Check(script.Contains(t.Name) && config.Contains("domain:"+t.Name),"Google PAC and VPN "+t.Name);
            Check(inbound.Any(x=>x.GetProperty("listen").GetString()==t.Address && x.GetProperty("settings").GetProperty("address").GetString()==t.Name),"TCP listener "+t.Name);
            var access="local accepted tcp:example [app-"+t.Name+" -> vpn]";
            Check(AiTunnel.ObservedRoute(access,ai)=="TCP · "+t.Name && AiTunnel.ObservedRoute(access,other)==null,"route label");
        }
        var old=Encoding.UTF8.GetBytes("# Тест\r\n192.0.2.2 example.org\n");
        File.WriteAllBytes(file,old);
        Check(AiDesktop.Apply(ai,file) && !File.ReadAllText(file).Contains("chatgpt.com"),"Google only");
        Check(!AiDesktop.Apply(ai,file),"Google idempotent");
        Check(AiDesktop.Apply(both,file) && File.ReadAllText(file).Contains("chatgpt.com"),"add OpenAI");
        Check(AiDesktop.Apply(["chatgpt.com"],file) && !File.ReadAllText(file).Contains("aicode.googleapis.com"),"drop Google");
        AiDesktop.Apply(both,file);
        Check(AiDesktop.Clear(file) && File.ReadAllBytes(file).SequenceEqual(old),"joint cleanup");
        File.WriteAllText(file,"192.0.2.2 AICODE.GOOGLEAPIS.COM.");
        Reject(()=>AiDesktop.Apply(ai,file),"preserve Google host");
        Check(File.ReadAllText(file)=="192.0.2.2 AICODE.GOOGLEAPIS.COM.","conflict atomicity");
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
LanguageChecks.Run(Check);
RouteChecks.Run(Check);
await UpdateChecks.Run(Check,args);
Console.WriteLine($"PASS: {passed} checks");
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
