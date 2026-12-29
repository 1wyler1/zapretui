using System.IO;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZapretUI.Services;

internal static class VpnTunnelChecks
{
    internal static async Task HandoverAsync(Action<bool,string> check)
    {
        check(VpnTunnel.IsRetired("Wintun Tunnel",OperationalStatus.Down,false,false,0),
            "removed Wintun name reappearing in Windows is not an active device");
        foreach (var state in new[] {
            ("Wintun Tunnel",OperationalStatus.Up,false,false,0),
            ("Wintun Tunnel",OperationalStatus.Down,true,false,0),
            ("Wintun Tunnel",OperationalStatus.Down,false,true,0),
            ("Wintun Tunnel",OperationalStatus.Down,false,false,1),
            ("Other adapter",OperationalStatus.Down,false,false,0),
            ("Wintun Tunnel",OperationalStatus.Unknown,false,false,0) })
            check(!VpnTunnel.IsRetired(state.Item1,state.Item2,state.Item3,state.Item4,state.Item5),
                "do not ignore another adapter or a live binding");
        check(!VpnTunnel.Released(46,46,15,15), "old NIC must be absent");
        check(!VpnTunnel.Released(46,0,15,15), "unknown interface is not proof of removal");
        check(!VpnTunnel.Released(46,null,46,15) && !VpnTunnel.Released(46,null,15,46),
            "both old half-routes must be gone");
        check(VpnTunnel.Released(46,null,15,15), "physical routes restored");
        check(!VpnTunnel.Released(null,55,15,15), "do not take over another adapter");
        int n = 0;
        check(await VpnTunnel.WaitUntilAsync(() => ++n == 38, 50, 1, default) && n == 38,
            "late release can recover after the old 20-poll budget");
        n = 0;
        check(!await VpnTunnel.WaitUntilAsync(() => { n++; return false; }, 3, 1, default) && n == 4,
            "persistent adapter conflict has a deadline");
        using var cancel = new CancellationTokenSource();
        var pending = VpnTunnel.WaitUntilAsync(() => false, 50, 1000, cancel.Token);
        cancel.Cancel();
        try { await pending; check(false,"adapter wait ignored cancellation"); }
        catch (OperationCanceledException) { check(true,"cancel pending adapter wait"); }

        n = 0;
        check(await AiTunnel.PollAdapterAsync(() => ++n < 3 ? VpnTunnel.Routes : null, default) && n == 3,
            "two transient route misses do not tear down a healthy tunnel");
        n = 0;
        check(!await AiTunnel.PollAdapterAsync(() => { n++; return VpnTunnel.Routes; }, default) && n == 3,
            "persistent missing routes still fail");
        n = 0;
        check(!await AiTunnel.PollAdapterAsync(() => { n++; return VpnTunnel.Stopped; }, default) && n == 1,
            "real router exit is immediate");
        using var stop = new CancellationTokenSource();
        using var blocked = new ManualResetEventSlim(false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = AiTunnel.PollAdapterAsync(() => { entered.TrySetResult(); blocked.Wait(3000); return null; },stop.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            stop.Cancel();
            await probe.WaitAsync(TimeSpan.FromSeconds(1));
            check(false, "stale successful status after cancellation");
        }
        catch (OperationCanceledException) { check(true, "cancel UI probe without waiting for blocked service"); }
        finally { blocked.Set(); }
        string[] errors = [VpnTunnel.Busy,VpnTunnel.Routes,VpnTunnel.Stopped,VpnTunnel.Integrity,VpnTunnel.Bridge,VpnTunnel.Launch,VpnTunnel.AppLaunch];
        foreach (bool en in new[] {true,false})
        {
            var messages = errors.Select(code => AiTunnel.AdapterFailure(code,en).Message).ToArray();
            check(messages.Distinct().Count() == errors.Length && !AiTunnel.AdapterFailure("private.example",en)
                .Message.Contains("private.example"),"adapter errors distinguish causes and do not expose broker text");
        }
    }

    internal static void Run(Action<bool,string> check)
    {
        const string app=@"D:\Мои программы\Browser\browser.EXE", engine=@"C:\Program Files\ZapretUI\xray.exe";
        check(VpnTunnel.ValidApp(app) && VpnTunnel.ValidApp(@"C:\a.exe"),"local Windows EXE");
        foreach (var invalid in new string?[]{null,"","*.exe","a.exe",@"\\server\share\a.exe",@"\\?\C:\a.exe",
            @"D:\..\a.exe",@"D:\.\browser.exe",@"D:\\app.exe","D:/app.exe",@"D:\sub \app.exe",@"D:\dir.\app.exe",
            "C:\\a\n.exe",@"C:\a.exe:other.exe",@"C:\*.exe",@"C:\.exe",@"C:\app.dll",@"C:\winws2.exe",
            @"C:\zapretUI.exe",@"C:\ZapretUI.Service.exe",engine,@"C:\"+new string('a',260)+".exe"})
            check(!VpnTunnel.ValidApp(invalid),"invalid process path");
        string[] many=Enumerable.Range(0,VpnTunnel.MaxApps+1).Select(i=>$@"D:\app{i}.exe").ToArray();
        check(VpnTunnel.LoadApps([app,app.ToLowerInvariant(),engine]).SequenceEqual([app]),"app list normalized");
        check(VpnTunnel.LoadApps(many).Length==VpnTunnel.MaxApps && VpnTunnel.LoadApps(null).Length==0,"app count");
        var full=new TunnelRequest(true,[],15000,Guid.NewGuid());
        var selective=full with {Full=false,Apps=[app]};
        foreach(var q in new TunnelRequest?[]{null, full with {Apps=null!}, full with {Port=80},full with {Port=65536},
            full with {Apps=[app]},full with {LocalId=Guid.Empty},selective with {Apps=[]},
            selective with {Apps=[app,app.ToLowerInvariant()]},selective with {Apps=many},
            selective with {Apps=[engine]},selective with {Apps=[null!]}})
        {
            try { VpnTunnel.Validate(q); check(false,"invalid TUN request accepted"); }
            catch(InvalidDataException){ check(true,"invalid TUN request rejected"); }
        }
        check(!VpnTunnel.ValidApp(@"C:\ZapretUI.AppRouter.exe"),"no router recursion");
        check(VpnSites.OverridesVideoRelay(["googlevideo.com"]) &&
            VpnSites.OverridesVideoRelay(["rr2---sn-abc.googlevideo.com"]) &&
            !VpnSites.OverridesVideoRelay(["youtube.com","spotify.com","googlevideo.com.example","test.googlevideo.com"]),
            "video override warning follows the PAC media scope");
        try { VpnTunnel.Router(selective,engine); check(false,"selective created adapter"); }
        catch (InvalidDataException) { check(true,"selective cannot create TUN routes"); }
        foreach(var q in new[]{full})
        {
            var json=VpnTunnel.Router(q,engine);
            var router=JsonNode.Parse(json)!;
            var options=router["inbounds"]![0]!["settings"]!;
            check(options["autoSystemRoutingTable"]!.AsArray().Select(i=>i!.ToString()).SequenceEqual(
                new[]{"0.0.0.0/1","128.0.0.0/1","::/1","8000::/1"}),"dual stack routes");
            check((options["dns"]!=null)==q.Full && (options["autoSystemWfpBlockLeak"]!=null)==q.Full,"only full handles DNS");
            var rules=router["routing"]!["rules"]!.AsArray();
            check(rules[0]!["process"]![1]!.ToString()==engine.Replace('\\','/') &&
                rules[0]!["outboundTag"]!.ToString()=="direct","avoid routing loop");
            check(rules[^1]!["network"]!.ToString()=="tcp,udp" &&
                rules[^1]!["outboundTag"]!.ToString()==(q.Full?"bridge":"direct"),"internet policy");
            var peer=router["outbounds"]![2]!["settings"]!["vnext"]![0]!;
            check(peer["address"]!.ToString()=="127.0.0.1" && peer["port"]!.GetValue<int>()==q.Port &&
                peer["users"]![0]!["id"]!.GetValue<Guid>()==q.LocalId,"ephemeral loopback peer");
            var profile=AiServices.Parse("trojan://synthetic@vpn.example.invalid:443");
            var config=AiServices.Config(profile,[],10800,10801,[]);
            var client=JsonNode.Parse(VpnTunnel.WithBridge(config,q,"Ethernet"))!;
            var incoming=client["inbounds"]!.AsArray().Last()!;
            check(incoming["listen"]!.ToString()=="127.0.0.1" && incoming["port"]!.GetValue<int>()==q.Port &&
                incoming["settings"]!["clients"]![0]!["id"]!.GetValue<Guid>()==q.LocalId,"matching private bridge");
            check(client["outbounds"]![1]!["streamSettings"]!["sockopt"]!["interface"]!.ToString()=="Ethernet" &&
                client["routing"]!["rules"]![0]!["inboundTag"]![0]!.ToString()==VpnTunnel.Inbound,"transport pinned");
            check(!json.Contains("synthetic") && !json.Contains("vpn.example.invalid"),"router excludes user profile");
            try {VpnTunnel.WithBridge(config,q,VpnTunnel.Name);check(false,"loop binding accepted");}
            catch(InvalidDataException){check(true,"loop binding rejected");}
        }
        var fixture=AiServices.Parse("trojan://synthetic@vpn.example.invalid:443");
        foreach(var domains in new string[][]{[],["example.com","spotify.com"]})
        {
            var json=AiServices.Config(fixture,domains,10800,10801,[]);
            var appJson=VpnTunnel.WithBridge(json,selective,null);
            var updated=JsonNode.Parse(appJson)!;
            var before=JsonNode.Parse(json)!;
            var socks=updated["inbounds"]!.AsArray().Last()!;
            var user=socks["settings"]!["users"]![0]!;
            check(socks["protocol"]!.ToString()=="socks" && socks["listen"]!.ToString()=="127.0.0.1" &&
                socks["port"]!.GetValue<int>()==selective.Port && socks["settings"]!["udp"]!.GetValue<bool>() &&
                socks["settings"]!["auth"]!.ToString()=="password" && user["user"]!.ToString()=="zui" &&
                user["pass"]!.ToString()==selective.LocalId.ToString("N"), "authenticated local EXE listener");
            check(!appJson.Contains("autoSystem") && !appJson.Contains("wintun") && !appJson.Contains("browser.EXE") &&
                !appJson.Contains("198.18.") && updated["dns"]==null,"no application path, system routes or DNS on selective");
            var rules=updated["routing"]!["rules"]!.AsArray();
            check(rules[0]!["inboundTag"]![0]!.ToString()==VpnTunnel.AppInbound &&
                rules[0]!["outboundTag"]!.ToString()=="vpn","apps go to selected server");
            rules.RemoveAt(0);
            updated["inbounds"]!.AsArray().RemoveAt(2);
            check(JsonNode.DeepEquals(updated,before),"site, diagnostic and server settings unaffected by EXE");
            var pinned=JsonNode.Parse(VpnTunnel.PinTransport(json,"Ethernet"))!;
            check(pinned["outbounds"]![1]!["streamSettings"]!["sockopt"]!["interface"]!.ToString()=="Ethernet" &&
                JsonNode.DeepEquals(pinned["inbounds"],before["inbounds"]),"isolated speed test under full VPN");
        }
        var settings=JsonSerializer.Deserialize<AppSettings>("{}")!;
        check(!settings.VpnFullTunnel && VpnTunnel.LoadApps(settings.VpnApplications).Length==0,"upgrade remains selective");
        settings.VpnFullTunnel=true;
        settings.VpnApplications=[app];
        var saved=JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
        check(saved.VpnFullTunnel && saved.VpnApplications!.SequenceEqual([app]),"mode preserves choices");
    }
}
