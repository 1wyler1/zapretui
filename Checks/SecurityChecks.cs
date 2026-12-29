using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using ZapretUI.Services;

internal static class SecurityChecks
{
    internal static async Task Run(Action<bool,string> check, Action<Action,string> reject, string[] args)
    {
        var sid = new SecurityIdentifier("S-1-5-21-101-102-103-1001");
        var acl = new RawAcl(StandardUser.ObjectAcl(sid),0);
        check(acl.Count == 2 && acl[0] is CommonAce user && user.SecurityIdentifier == sid &&
            acl[1] is CommonAce system && system.SecurityIdentifier.IsWellKnown(WellKnownSidType.LocalSystemSid),
            "limited child default ACL contains only the same user and SYSTEM");
        for (int i=0; i<acl.Count; i++)
            check(acl[i] is CommonAce { AceQualifier: AceQualifier.AccessAllowed, AccessMask: 0x10000000, AceFlags: AceFlags.None },
                "limited user can create both ends of child pipes");
        var cause=new IOException("do not log server.example",new System.ComponentModel.Win32Exception(5));
        var events=new SupportEvents();
        foreach (var step in Enum.GetValues<AiTunnel.StartupStep>())
        {
            var ru=AiTunnel.Failure(step,cause,false);
            var en=AiTunnel.Failure(step,cause,true);
            check(ru!=en && ru.Contains("Win32 5") && en.Contains("Win32 5") &&
                !ru.Contains("server.example") && !en.Contains("server.example"),"private localized startup errors "+step);
            events.Observe(ru);
        }
        check(events.Snapshot().Detail.Contains("AI_LAUNCH_DENIED") && events.Snapshot().Detail.Contains("AI_SERVICE"),
            "support report distinguishes child process and broker failures");
        var desktop=AiTunnel.Failure(AiTunnel.StartupStep.Desktop,new AiServices.ConfigError("hosts",cause),false);
        check(desktop=="[AI_DESKTOP · Win32 5] hosts","desktop route error retains the code without private details");
        foreach (var host in new[]{"127.0.0.1","::1","::ffff:127.0.0.1","10.0.0.1","192.168.1.1","169.254.169.254",
            "198.19.0.2","2001:db8::1","2002:abcd::1","2001::1","fc00::1","0.0.0.0"})
        {
            var ip=IPAddress.Parse(host);
            check(!NetworkPolicy.Public(ip),"special IP "+host);
            check(!TelegramWsProxy.Allowed(ip,443),"deny bridge "+host);
            reject(()=>AiSubscription.Address("https://"+(host.Contains(':')?"["+host+"]":host)+"/"),"deny private subscription "+host);
        }
        foreach (var host in new[]{"149.154.175.211","91.108.4.1","2001:b28:f23d::1"})
        {
            var ip=IPAddress.Parse(host);
            check(TelegramWsProxy.Allowed(ip,443) && TelegramWsProxy.Allowed(ip,80) &&
                !TelegramWsProxy.Allowed(ip,25),"Telegram network "+host);
        }
        check(!TelegramWsProxy.Allowed(IPAddress.Parse("8.8.8.8"),443),"public non-Telegram");
        check(AiRouting.SafeInactive("file:///test")=="" && AiRouting.SafeInactive("javascript:test")=="" &&
            AiRouting.SafeInactive("https://example.org/p.pac")!="","inactive PAC restrictions");

        using (var server=new TcpListener(IPAddress.Loopback,0))
        {
            server.Start();
            IPEndPoint[] endpoints=[(IPEndPoint)server.LocalEndpoint];
            check(ListenerOwner.Owns(Environment.ProcessId,endpoints),"local PID");
            check(!ListenerOwner.Owns(0,endpoints),"foreign PID");
        }
        check(GitHubUpdates.ReleaseHost(new Uri("https://release-assets.githubusercontent.com/a")),"asset host");
        foreach(var url in new[]{"http://github.com/a","https://github.com.example.org","https://example.org@github.com/","https://github.com:7890/"})
            check(!GitHubUpdates.ReleaseHost(new Uri(url)),"untrusted update location");
        const string key="vless://11111111-2222-4333-8444-555555555555@vpn.example:443?";
        foreach(var query in new[]{"security=none&encryption=NONE","security=none&encryption=invalid",
            "security=tls&allowInsecure=True","security=tls&insecure=TRUE","security=tls&allowInsecure=0&allowInsecure=1"})
            reject(()=>AiServices.Parse(key+query), "profile validation "+query);
        AiServices.Profile Parse(string json) => AiServices.Parse(key+"security=tls&type=xhttp&extra="+Uri.EscapeDataString(json));
        foreach (string json in new[]{"""{"unknown":1}""","""{"downloadSettings":{"security":"none"}}""",
            """{"downloadSettings":{"address":"localhost","security":"tls"}}""",
            """{"downloadSettings":{"address":"127.0.0.1","security":"tls"}}""",
            """{"downloadSettings":{"port":70000,"security":"tls"}}""",
            """{"downloadSettings":{"security":"tls","tlsSettings":{"allowInsecure":true}}}""",
            """{"downloadSettings":{"security":"tls","Security":"none"}}"""})
            reject(()=>Parse(json),"reject untrusted XHTTP");
        var profile=Parse("""{"downloadSettings":{"address":"8.8.8.8","security":"tls","network":"xhttp","port":443}}""");
        var config=AiServices.Config(profile,["example.org"],12345);
        var pinned=await NetworkPolicy.PinEndpoints(config,false,default);
        check(pinned.Contains("8.8.8.8"),"public literal download endpoint");
        var local=AiServices.Config(AiServices.Parse("trojan://test@192.168.1.1:443"),["example.org"],12345);
        check(await NetworkPolicy.PinEndpoints(local,false,default)==local,"manual LAN allowed");
        try {await NetworkPolicy.PinEndpoints(local,true,default); check(false,"private subscription");}
        catch(IOException){check(true,"private subscription server rejected");}

        static bool Protected(string sddl)=>SafeFiles.ProtectedAcl(new RawSecurityDescriptor(sddl));
        check(Protected("O:SYG:SYD:(A;;FA;;;BA)(A;;GR;;;BU)"),"read-only users are allowed");
        check(Protected("O:BAG:SYD:(A;;GA;;;SY)(A;IOCI;GW;;;BU)"),"inherit-only permission");
        check(!Protected("O:SYG:SYD:(A;;0x40000000;;;BU)"),"raw generic write");
        check(!Protected("O:SYG:SYD:(A;;0x10000000;;;WD)"),"raw generic all");
        check(!Protected("O:SYG:SYD:(A;;0x00000040;;;BU)"),"delete child");
        check(!Protected("O:BUG:SYD:(A;;FA;;;SY)"),"reject untrusted owner");
        check(!Protected("O:SYG:SY"),"reject missing DACL");
        string programFiles=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        reject(()=>SafeFiles.RequireProtected(Path.GetPathRoot(programFiles)!),"reject drive root");
        SafeFiles.RequireProtected(programFiles+Path.DirectorySeparatorChar);
        SafeFiles.RequireProtected(Path.Combine(Environment.SystemDirectory,"kernel32.dll"));

        var root=Directory.CreateTempSubdirectory("ZapretUI-safe-");
        try
        {
            string file=Path.Combine(root.FullName,"a","list");
            var branch=Path.Combine(root.FullName,"branch");
            var child=Path.Combine(branch,"nested");
            var scratch=Path.Combine(child,"probe.txt");
            using (SafeFiles.Guard(scratch))
            {
                SafeFiles.Create(scratch,[1]);
                File.Move(scratch,scratch+".new");
                File.Delete(scratch+".new");
                foreach (var dir in new[]{child,branch})
                {
                    bool blocked=false;
                    try { Directory.Move(dir,dir+".moved"); }
                    catch(IOException ex) when(ex.HResult==unchecked((int)0x80070020)) { blocked=true; }
                    if(!blocked) Directory.Move(dir+".moved",dir);
                    check(blocked,"guard must prevent directory rename with ERROR_SHARING_VIOLATION");
                }
            }
            Directory.Move(branch,branch+".released");
            check(Directory.Exists(branch+".released"),"guard releases directory handles");
            using (SafeFiles.Guard(file)) SafeFiles.Create(file,[1,2,3]);
            var lockName=file+".lock";
            using (SafeFiles.LockFile(lockName))
                reject(()=>{using var second=SafeFiles.LockFile(lockName);},"exclusive profile lock");
            using (var again=SafeFiles.LockFile(lockName)) check(!again.IsInvalid,"profile lock released");
            reject(()=>SafeFiles.RequireProtected(file),"reject user-owned file chain");
            var missing=Path.Combine(root.FullName,"absent","leaf");
            try { SafeFiles.RequireProtected(missing); check(false,"untrusted ancestor"); }
            catch(IOException ex) { check(ex.InnerException==null,"reject unsafe ACL before opening missing target"); }
            check(!Directory.Exists(Path.GetDirectoryName(missing)),"ACL inspection must not create directories");
            reject(()=>SafeFiles.Create(file,[4]),"no overwrite");
            reject(()=>SafeFiles.Read(file,1),"bounded read");
            check(SafeFiles.Read(file,3).SequenceEqual(new byte[]{1,2,3}),"file unchanged");
            check(Installation.Validate(root.FullName)==1,"reject user-owned target");
            check(Installation.Validate(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "ZapretUI-test-"+Guid.NewGuid().ToString("N")))==0,"Program Files target");
        }
        finally { root.Delete(true); }

        if (args is ["--guard-link",var junction])
        {
            check((File.GetAttributes(junction)&FileAttributes.ReparsePoint)!=0,"junction fixture");
            reject(()=> {using var lease=SafeFiles.Guard(Path.Combine(junction,"probe.txt"));},"junction refused");
        }

        if (args is ["--shell-test"])
        {
            Exception? error = null;
            var thread = new Thread(()=> {
                try { object shell=DesktopShell.Resolve(); GC.KeepAlive(shell); }
                catch(Exception ex){error=ex;}
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if(error!=null) throw error;
            check(true,"Explorer desktop available");
        }

        if (args is ["--runtime-test"])
        {
            string core=ZapretRunner.RuntimePath(AppContext.BaseDirectory);
            using (RuntimeIntegrity.Verify(core,true)) check(true,"runtime hash");
            var exclusions = DomainRules.Read(Path.Combine(core,"lists","list-exclude.txt"));
            foreach (var host in VpnSites.TwitchPlayback)
                check(DomainRules.Matches(host,exclusions),"Twitch playback excluded in deployed core "+host);
            check(!DomainRules.Matches("other.live-video.net",exclusions),"shared streaming domains remain scoped");
            string sample = Path.Combine(core,"lua","blobs.lua");
            // Only the disposable test copy can have a test marker.
            if (File.Exists(Path.Combine(AppContext.BaseDirectory,"fixture-only.marker")))
            {
                var original = File.ReadAllBytes(sample);
                try
                {
                    File.AppendAllText(sample,"\n-- sample");
                    reject(()=> {using var result = RuntimeIntegrity.Verify(core);},"changed Lua refused");
                }
                finally { File.WriteAllBytes(sample,original); }
                string router = Path.Combine(core,"bin",VpnTunnel.AppBinary);
                string held = router + ".fixture";
                File.Move(router,held);
                try
                {
                    using (RuntimeIntegrity.Verify(core)) check(true,"strategy without optional VPN helper");
                    reject(()=> {using var result = RuntimeIntegrity.Verify(core,true);},"missing app router refused");
                    using (var output = new FileStream(router,FileMode.CreateNew,FileAccess.Write))
                        output.WriteByte(0);
                    reject(()=> {using var result = RuntimeIntegrity.Verify(core,true);},"changed app router refused");
                }
                finally { File.Move(held,router,true); }
            }
            using var tunnel=new AiTunnel();
            using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(12));
            await tunnel.StartCoreAsync(AiServices.Parse("trojan://demo@vpn.invalid:443"),["example.invalid"],limit.Token,[]);
            check(tunnel.Running && tunnel.Port>0,"real Xray local sockets");
        }
    }
}
