using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using ZapretUI.Services;

internal class BrokerChecks
{
    private static int count;
    private static void Check(bool ok,string message)
    {
        if(!ok) throw new Exception(message);
        count++;
    }

    private static void CheckClientFolder()
    {
        var root=Directory.CreateTempSubdirectory("ZapretUI-Layout-");
        try
        {
            var home=Directory.CreateDirectory(Path.Combine(root.FullName,"Service")).FullName;
            var target=Path.Combine(root.FullName,"Рабочий стол","Zapret UI");
            Check(ClientPackage.Folder(home)==home,"integrated client");
            Check(ClientCleanup.RemoveRegistered(home)==0,"integrated client left to Inno");
            string stage=Directory.CreateDirectory(Path.Combine(home,".client")).FullName;
            foreach(string bad in new[]{"relative",root.FullName,home,Path.Combine(home,"nested"),
                    @"\\server\share\app",@"C:\",@"C:\temp\..\app",@"C:\temp:alt",@"C:\temp.\app"})
            {
                try {ClientPackage.Validate(bad,home);Check(false,"invalid client path");}
                catch(InvalidDataException){count++;}
            }
            File.WriteAllText(Path.Combine(home,"client-location.txt"),target+"\r\n",System.Text.Encoding.UTF8);
            Check(ClientPackage.Folder(home)==target,"registered unicode client location");
            var app=Path.Combine(stage,"ZapretUI.exe");
            File.WriteAllText(app,"example");
            const string link = "Uninstall ZapretUI.lnk";
            File.WriteAllText(Path.Combine(stage,link),"test shortcut");
            var sub=Directory.CreateDirectory(Path.Combine(stage,"core","v1","ai")).FullName;
            var vpn=Path.Combine(sub,"xray.exe");
            File.WriteAllText(vpn,"xray-test");
            File.WriteAllText(Path.Combine(home,"ZapretUI.Service.exe"),"protected");
            ClientPackage.Inventory(home);
            Check(ClientPackage.Files(home).Count()==3,"inventory only contains client files");
            using var user=WindowsIdentity.GetCurrent();
            if(new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
            {
                try {ClientPackage.Install(home,target);Check(false,"elevated deployment");}
                catch(UnauthorizedAccessException){count++;}
                return;
            }
            ClientPackage.Probe(home,target);
            Check(!Directory.Exists(target),"probe does not leave an installation behind");
            Directory.CreateDirectory(target);
            var exe=Path.Combine(target,"ZapretUI.exe");
            var copy=Path.Combine(target,"core","v1","ai","xray.exe");
            File.WriteAllText(exe,"unrelated");
            try {ClientPackage.Probe(home,target);Check(false,"early detection of unrelated app");}
            catch(IOException){count++;}
            try {ClientPackage.Install(home,target);Check(false,"replaced unrelated app");}
            catch(IOException){count++;}
            Check(File.ReadAllText(exe)=="unrelated","collision preserved");
            File.Delete(exe);
            File.WriteAllText(vpn,"corrupt");
            try {ClientPackage.Install(home,target);Check(false,"accepted modified payload");}
            catch(InvalidDataException){count++;}
            Check(!File.Exists(exe) && !File.Exists(copy),"no partial files");
            File.WriteAllText(vpn,"xray-test");
            ClientPackage.Install(home,target);
            Check(File.ReadAllText(copy)=="xray-test" && File.ReadAllText(exe)=="example","full client payload");
            Check(File.ReadAllText(Path.Combine(target,link))=="test shortcut","uninstall shortcut beside client");
            Check(!File.Exists(Path.Combine(target,"ZapretUI.Service.exe")),"no service in writable directory");
            var extra=Path.Combine(target,"notes.txt");
            File.WriteAllText(extra,"keep");
            var driverDir=Directory.CreateDirectory(Path.Combine(stage,"core","v1.0.55","bin")).FullName;
            var oldDriver=Path.Combine(driverDir,"WinDivert64.sys");
            File.WriteAllText(oldDriver,"old test driver");
            ClientPackage.Inventory(home,target);
            File.Delete(exe); // The synthetic text fixture has no executable version metadata.
            ClientPackage.Install(home,target);
            var installedDriver=Path.Combine(target,"core","v1.0.55","bin","WinDivert64.sys");
            File.Delete(oldDriver);
            ClientPackage.Inventory(home,target);
            Check(File.Exists(installedDriver),"previous version installed");
            using (var busy=new FileStream(installedDriver,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                Check(ClientCleanup.RemoveRegistered(home)==ClientCleanup.Busy,"readable file locked against deletion");
                Check(File.Exists(exe)&&File.Exists(Path.Combine(target,link)),"failed preflight keeps launcher and shortcut");
            }
            using var held=new FileStream(installedDriver,FileMode.Open,FileAccess.Read,FileShare.None);
            var release=Task.Run(async ()=>{await Task.Delay(350);held.Dispose();});
            File.WriteAllText(copy,"changed");
            Check(ClientCleanup.RemoveRegistered(home)==0,"retry client cleanup");
            Check(ClientCleanup.RemoveRegistered(home)==0,"repeat removal");
            release.GetAwaiter().GetResult();
            Check(!File.Exists(installedDriver) && !Directory.Exists(Path.Combine(target,"core","v1.0.55")),
                "retry a locked file and remove empty former core version");
            Check(!File.Exists(exe) && File.Exists(copy) && File.Exists(extra),"only original files removed");
            Check(!File.Exists(Path.Combine(target,link)),"remove uninstall shortcut with client");
            Check(File.ReadAllText(Path.Combine(home,"ZapretUI.Service.exe"))=="protected","service untouched");
        }
        finally {root.Delete(true);}
    }

    // Use published payloads in a private fixture. Never run the installer or touch SCM.
    private static void CheckUpgrade(string oldLauncher,string oldPublish,string publish)
    {
        var root=Directory.CreateTempSubdirectory("ZuiUpgrade-");
        try
        {
            var home=Directory.CreateDirectory(Path.Combine(root.FullName,"Service")).FullName;
            var stage=Path.Combine(home,".client");
            var target=Directory.CreateDirectory(Path.Combine(root.FullName,"Приложение")).FullName;
            var exe=Path.Combine(target,"ZapretUI.exe");
            var manifest=Path.Combine(home,"client-files.txt");
            File.WriteAllText(Path.Combine(home,"client-location.txt"),target);
            void Stage(string source)
            {
                if(Directory.Exists(stage)) Directory.Delete(stage,true);
                foreach(var file in Directory.GetFiles(source,"*",SearchOption.AllDirectories))
                {
                    string rel=Path.GetRelativePath(source,file);
                    if(rel is "ZapretUI.Launcher.exe" or "ZapretUI.Service.exe" || rel.EndsWith(".pdb")) continue;
                    var dest=Path.Combine(stage,rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Copy(file,dest);
                }
                File.WriteAllText(Path.Combine(stage,"Uninstall ZapretUI.lnk"),"test link");
                ClientPackage.Inventory(home,target,pending:true);
            }
            void Deploy()
            {
                ClientPackage.Probe(home,target);
                ClientPackage.Install(home,target,pending:true);
                foreach(var name in new[]{"client-files.txt","client-core-history.txt"})
                    File.Copy(Path.Combine(stage,name),Path.Combine(home,name),true);
            }
            string[] Snapshot()=>Directory.GetFiles(target,"*",SearchOption.AllDirectories)
                .Select(x=>Path.GetRelativePath(target,x)+" "+Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(x))))
                .Order().ToArray();
            Stage(publish);
            Deploy();
            var clean=Snapshot();
            Check(clean.Length>10,"full reference package");
            ClientPackage.Remove(home,target);
            Directory.CreateDirectory(target);
            File.Copy(oldLauncher,exe);
            Check(ClientPackage.IsLegacyLauncher(target),"real 1.0.55 launcher metadata");
            Deploy();
            Check(clean.SequenceEqual(Snapshot()),"1.0.55 launcher upgrade matches clean client");
            ClientPackage.Remove(home,target);
            Stage(oldPublish);
            Deploy();
            var before=Snapshot();
            var inventory=File.ReadAllText(manifest);
            Stage(publish);
            using(var locked=new FileStream(exe,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                try { Deploy(); Check(false,"locked executable"); }
                catch(IOException){count++;}
                catch(UnauthorizedAccessException){count++;}
            }
            Check(before.SequenceEqual(Snapshot()) && inventory==File.ReadAllText(manifest),"failed update restores files and inventory");
            Deploy();
            Check(clean.SequenceEqual(Snapshot()),"1.1.0 upgrade matches clean client");
            Check(!Directory.Exists(Path.Combine(target,"core","v1.1.0")),"old runtime removed");
            Deploy();
            Check(clean.SequenceEqual(Snapshot()),"repair is idempotent");
            Console.WriteLine($"{clean.Length} client files matched by path and SHA-256");
        }
        finally {root.Delete(true);}
    }

    private static void CheckShutdown()
    {
        string home=AppContext.BaseDirectory;
        string driver=Path.Combine(RunnerPaths.RuntimePath(home),"bin","WinDivert64.sys");
        Check(Removal.IsOwnDriver(home,driver),"driver registered in current runtime");
        Check(Removal.IsOwnDriver(home,@"\??\"+driver.ToUpperInvariant()),"NT driver path");
        Check(!Removal.IsOwnDriver(home,null),"missing driver registration");
        Check(!Removal.IsOwnDriver(home,driver+".old"),"different driver");
        Check(!Removal.IsOwnDriver(home,Path.Combine(home,"core","v0.1.2","bin","WinDivert64.sys")),"another version");
        Check(!Removal.IsOwnDriver(home,Path.Combine(home,"other","WinDivert64.sys")),"third-party copy");

        string name="TestExit"+Guid.NewGuid().ToString("N")[..8]+".exe";
        string host=Path.Combine(home,name);
        string token=Guid.NewGuid().ToString("N");
        using var ready=new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\ZapretUI.Check."+token);
        File.Copy(Path.Combine(home,"BrokerChecks.exe"),host);
        try
        {
            using var child=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(host,
                "--test-exit "+token){UseShellExecute=false,CreateNoWindow=true})!;
            Check(ready.WaitOne(8000),"test child registered its exit event");
            Check(Removal.WaitForImage(Path.Combine(home,"other",name),true,200) && !child.HasExited,
                "identical name at another path is ignored");
            Check(!Removal.WaitForImage(host,false,100) && !child.HasExited,"timeout never forces termination");
            Check(Removal.WaitForImage(host,true,5000) && child.WaitForExit(1000) && child.ExitCode==0,
                "request normal exit and wait for process");
            Check(Removal.WaitForImage(host,true,100),"already closed");
        }
        finally {File.Delete(host);}
    }

    static async Task Main(string[] args)
    {
        if(args is ["--test-exit",string idText] && Guid.TryParseExact(idText,"N",out _))
        {
            using var signal=new EventWaitHandle(false,EventResetMode.AutoReset,BrokerProtocol.ExitEvent(Environment.ProcessId));
            using var ready=EventWaitHandle.OpenExisting(@"Local\ZapretUI.Check."+idText);
            ready.Set();
            Environment.ExitCode=signal.WaitOne(10000) ? 0 : 10;
            return;
        }
        if(args is ["--test-client",string token] && Guid.TryParseExact(token,"N",out _))
        {
            using var connection=BrokerClient.Connect("ZapretUI.Test."+token);
            await BrokerProtocol.Send(connection,new BrokerRequest(Operation.Status),default);
            var response=await BrokerProtocol.Read<BrokerReply>(connection,default);
            if(response.Pid!=Environment.ProcessId) throw new IOException();
            return;
        }
        if(args is ["--layout", var oldLauncher, var oldPublish, var publish])
        {
            CheckUpgrade(oldLauncher,oldPublish,publish);
            Console.WriteLine($"PASS {count} deployment checks");
            return;
        }
        DnsLeaseChecks.Run(Check);
        CheckShutdown();
        CheckClientFolder();
        byte[][] files=["example.org\n"u8.ToArray(),[],[]];
        var q=new BrokerRequest(Operation.Start,"V3",Lists:files);
        foreach(var item in StrategyStore.Load())
            Check(BrokerProtocol.Resolve(q with {Code=item.ShortCode}).Args.SequenceEqual(item.Args),item.Name);
        var plan=new AdaptivePlan("V3","V3","V3","S1","V1","V6");
        Check(BrokerProtocol.Resolve(q with {Code="A1",Plan=plan}).Plan==plan,"fixed adaptive plan");
        foreach(var bad in new[]{q with {Code="unknown"},q with {Code="A1",Plan=plan with {Discord="unknown"}},
            q with {Lists=[[],[]]},q with {Lists=[[0],[],[]]},q with {Lists=[new byte[BrokerProtocol.ListLimit+1],[],[]]}})
        {
            try { BrokerProtocol.Resolve(bad); Check(false,"unsafe request accepted"); }
            catch(InvalidDataException) { count++; }
        }
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct=deadline.Token;
        using var user=WindowsIdentity.GetCurrent();
        var name="ZapretUI.Test."+Guid.NewGuid().ToString("N");
        using var server=NetworkService.CreatePipe(name,user.User!);
        var waiting=server.WaitForConnectionAsync(ct);
        using var client=BrokerClient.Connect(name);
        await waiting;
        Check(!BrokerClient.TrustedServer(client),"reject normal user as service");
        Check(client.GetAccessControl().GetOwner(typeof(SecurityIdentifier))!.Equals(user.User),"read pipe owner");
        Check(NetworkService.GetNamedPipeClientProcessId(server.SafePipeHandle,out int pid) && pid==Environment.ProcessId,"client PID");
        Check(NetworkService.IsImage(pid,Environment.ProcessPath!),"expected image");
        Check(!NetworkService.IsImage(pid,Environment.ProcessPath!+".other"),"reject other image");

        var root=Directory.CreateTempSubdirectory("ZapretUI-Broker-");
        try
        {
            NetworkService.WriteLists(root.FullName,files);
            Check(File.ReadAllBytes(Path.Combine(root.FullName,BrokerProtocol.ListNames[0])).SequenceEqual(files[0]),"snapshot");
            var adapter = Guid.NewGuid();
            var oldDns = new DnsPreset("192.0.2.1,192.0.2.2");
            var currentDns = oldDns;
            DnsBackup? saved = null;
            var dns = new DnsLease(_ => adapter, _ => currentDns, (_, value) => currentDns=value,
                () => saved, value => saved=value, DnsAdapter.Encrypted);
            var task=NetworkService.Session(server,root.FullName,0,ct,dns);
            async Task<BrokerReply> Call(BrokerRequest cmd)
            {
                await BrokerProtocol.Send(client,cmd,ct);
                return await BrokerProtocol.Read<BrokerReply>(client,ct);
            }
            Check((await Call(new(Operation.Status))) is {Pid:0,Error:null,Dns:null},"service status");
            Check((await Call(new(Operation.DnsStatus))).Dns==DnsState.Idle,"DNS status through pipe");
            var tunnel=new TunnelRequest(true,[],12345,Guid.NewGuid());
            var selective=tunnel with {Full=false,Apps=[@"D:\Мой каталог\плеер,1.exe",@"C:\Test;2\test.exe"]};
            using (var wire = new BinaryReader(new MemoryStream(TunnelHost.ApplicationFrame(selective,4242))))
            {
                Check(wire.ReadUInt32()==0x3155495A && wire.ReadInt32()==4242 &&
                    wire.ReadInt32()==selective.Port && System.Text.Encoding.ASCII.GetString(wire.ReadBytes(32))==selective.LocalId.ToString("N"),
                    "app router handshake");
                Check(wire.ReadInt32()==2,"router app count");
                foreach (var path in selective.Apps)
                    Check(System.Text.Encoding.Unicode.GetString(wire.ReadBytes(2*wire.ReadInt32()))==path,"exact app path");
                Check(wire.BaseStream.Position==wire.BaseStream.Length,"no trailing commands");
            }
            try {TunnelHost.ApplicationFrame(tunnel,4242); Check(false,"full frame accepted");}
            catch(InvalidDataException){Check(true,"full cannot request EXE routing");}
            Check((await Call(new(Operation.TunnelStatus))).Error==VpnTunnel.Stopped,"inactive adapter, not a temporary route miss");
            foreach(var bad in new BrokerRequest[]{
                new(Operation.TunnelStart), new(Operation.TunnelStart,Tunnel:tunnel),
                new(Operation.AppRouterStart,Xray:pid,Tunnel:tunnel),
                new(Operation.TunnelStart,Xray:pid,Tunnel:selective),
                new(Operation.AppRouterStart,Xray:pid,Tunnel:selective with {Apps=[]}),
                new(Operation.AppRouterStart,Xray:pid,Code:"V3",Tunnel:selective),
                new(Operation.Status,Tunnel:tunnel),new(Operation.TunnelStop,Tunnel:tunnel),
                new(Operation.TunnelStart,Xray:pid,Tunnel:tunnel with {LocalId=Guid.Empty}),
                new(Operation.TunnelStart,Xray:pid,Tunnel:tunnel with {Full=false}),
                new(Operation.TunnelStart,Xray:pid,Tunnel:tunnel with {Apps=[@"D:\app.exe"]}),
                new(Operation.TunnelStart,Xray:pid,Code:"V3",Tunnel:tunnel),
                new(Operation.TunnelStart,Xray:pid,Lists:files,Tunnel:tunnel)})
                Check((await Call(bad)).Error!=null && saved==null && currentDns==oldDns,"invalid adapter command");
            Check((await Call(new(Operation.TunnelStop))).Error==null,"stop idle adapter");
            Check((await Call(new(Operation.TunnelStop))).Error==null &&
                (await Call(new(Operation.TunnelStatus))).Error == VpnTunnel.Stopped &&
                (await Call(new(Operation.Status))).Error == null, "repeat stop keeps the shared service connection usable");
            if(DnsAdapter.Supported)
            {
                Check((await Call(new(Operation.DnsEnable,"1.2.3.4"))).Error!=null && saved==null,
                    "no arbitrary server from client");
                Check((await Call(new(Operation.DnsEnable,Guid.NewGuid().ToString("N")))).Dns==DnsState.NoAdapter &&
                    saved==null,"wrong interface is not changed");
                var enable = new BrokerRequest(Operation.DnsEnable,adapter.ToString("N"));
                foreach (var invalid in new[] {enable with {DnsId = "1.1.1.1"}, enable with {DnsId = "bad"},
                    enable with {DnsId = "ip:9.9.9.9,8.8.8.8"}, enable with {DnsId = "ip:127.0.0.1"},
                    enable with {DnsId = "ip:1.2.3.4:53"}, enable with {DnsId = "ip:010.0.0.1"},
                    enable with {DnsId = "google", Lists = files}, enable with {OpenAI = true},
                    q with {DnsId = "cloudflare"}})
                    Check((await Call(invalid)).Error != null && saved==null && currentDns == oldDns,
                        "only allow a catalog ID and adapter for the DNS operation");
                Check((await Call(enable)) is { Dns:DnsState.Active, DnsId:null } && saved?.Previous==oldDns &&
                    currentDns.Provider()?.Id == "cloudflare", "legacy client and reply over pipe");
                Check((await Call(new(Operation.Stop))).Error==null && currentDns!=oldDns,
                    "a strategy switch must not drop DNS");
                Check((await Call(new(Operation.DnsRestore))).Dns==DnsState.Idle && currentDns==oldDns && saved==null,
                    "DNS restore command");
                foreach (var provider in DnsCatalog.All.Append(DnsCatalog.Custom("192.168.0.1")!))
                {
                    var reply = await Call(enable with {DnsId=provider.Id});
                    Check(reply is { Dns:DnsState.Active, Error:null } && reply.DnsId == provider.Id &&
                        currentDns == DnsPreset.For(provider,DnsAdapter.Encrypted),
                        "only compiled server applied via pipe " + provider.Id);
                    var other = DnsCatalog.All.First(p => p != provider);
                    var status = await Call(new(Operation.DnsStatus,DnsId:other.Id));
                    Check(status.Dns == DnsState.Active && status.DnsId == provider.Id,
                        "DNS status reflects the actual provider rather than the request");
                    Check((await Call(new(Operation.DnsRestore,DnsId:other.Id))) is
                        { Dns:DnsState.Idle, DnsId:null } && currentDns == oldDns && saved==null,
                        "DNS restore clears active ID");
                }
                Check((await Call(enable with {DnsId="quad9"})).Dns == DnsState.Active,
                    "DNS recovered again for disconnect");
            }
            Check((await Call(q with {Code="unknown"})).Error!=null,"reject unknown profile");
            Check((await Call(new((Operation)999))).Error!=null,"reject unknown operation");
            Check((await Call(new(Operation.Stop))) is {Pid:0,Error:null},"idempotent stop");
            await BrokerProtocol.Send(client,new { Action=1,Arguments="unexpected" },ct);
            try { await task; Check(false,"extra argument accepted"); } catch(JsonException) {count++;}
            Check(currentDns==oldDns && saved==null,"broken UI connection restores the previous DNS");
        }
        finally { root.Delete(true); }
        using var oversized=new MemoryStream(BitConverter.GetBytes(int.MaxValue));
        try { await BrokerProtocol.Read<BrokerRequest>(oversized,ct); Check(false,"frame size"); }
        catch(InvalidDataException) { count++; }
        string id=Guid.NewGuid().ToString("N");
        using var second=NetworkService.CreatePipe("ZapretUI.Test."+id,user.User!);
        var start=new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute=false,CreateNoWindow=true };
        if(Path.GetFileNameWithoutExtension(start.FileName)=="dotnet") start.ArgumentList.Add(typeof(BrokerChecks).Assembly.Location);
        start.ArgumentList.Add("--test-client");
        start.ArgumentList.Add(id);
        using var child=System.Diagnostics.Process.Start(start)!;
        await second.WaitForConnectionAsync(ct);
        Check(NetworkService.GetNamedPipeClientProcessId(second.SafePipeHandle,out int childId) && childId==child.Id,"child process identity");
        Check(NetworkService.IsImage(childId,Environment.ProcessPath!), "peer image path");
        Check((await BrokerProtocol.Read<BrokerRequest>(second,ct)).Action==Operation.Status,"child request");
        await BrokerProtocol.Send(second,new BrokerReply(childId),ct);
        await child.WaitForExitAsync(ct);
        Check(child.ExitCode==0,"child received reply");
        try { await BrokerProtocol.Read<BrokerRequest>(second,ct); Check(false,"peer should disconnect"); }
        catch(IOException) {count++;}
        Console.WriteLine($"PASS {count} broker checks");
    }
}
