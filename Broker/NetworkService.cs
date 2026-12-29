using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ZapretUI.Services;

internal sealed class NetworkService : ServiceBase
{
    private readonly CancellationTokenSource _stop=new();
    private Task? _worker;
    internal NetworkService()
    {
        ServiceName=BrokerProtocol.ServiceName;
        CanShutdown=true;
        AutoLog=false;
    }

    protected override void OnStart(string[] args)
    {
        using var identity=WindowsIdentity.GetCurrent();
        if(!identity.IsSystem) throw new UnauthorizedAccessException();
        var sid=ServiceSetup.Owner();
        string lists=Path.Combine(AppContext.BaseDirectory,".engine-lists");
        PrepareLists(lists);
        // Recover a pending change even if the last service process crashed.
        DnsLease.SystemLease().Restore();
        Clean(lists);
        try { LegacyHosts.CleanLegacyHosts(); } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
        var first=CreatePipe(BrokerProtocol.PipeName,sid);
        _worker=Task.Run(()=>Run(first,lists,_stop.Token));
    }

    protected override void OnShutdown()=>OnStop();
    protected override void OnStop()
    {
        _stop.Cancel();
        _worker?.Wait(TimeSpan.FromSeconds(12));
    }

    internal static NamedPipeServerStream CreatePipe(string name,SecurityIdentifier sid)
    {
        var acl=new PipeSecurity();
        using var identity=WindowsIdentity.GetCurrent();
        acl.SetOwner(identity.User!);
        acl.SetAccessRuleProtection(true,false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),
            PipeAccessRights.FullControl,AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null),
            PipeAccessRights.FullControl,AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(sid,PipeAccessRights.ReadWrite|PipeAccessRights.Synchronize,AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous|PipeOptions.FirstPipeInstance,16384,16384,acl);
    }

    [DllImport("kernel32.dll")]
    internal static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out int pid);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process,int flags,StringBuilder path,ref int length);
    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(int access,bool inherit,int pid);

    internal static bool IsImage(int pid,string expected)
    {
        using var handle=OpenProcess(0x1000,false,pid);
        int length=32768;
        var path=new StringBuilder(length);
        return !handle.IsInvalid && QueryFullProcessImageNameW(handle,0,path,ref length) &&
            path.ToString().Equals(expected,StringComparison.OrdinalIgnoreCase);
    }

    private async Task Run(NamedPipeServerStream first,string lists,CancellationToken ct)
    {
        using var pipe=first;
        var home=ClientPackage.Folder(AppContext.BaseDirectory);
        try
        {
            while(!ct.IsCancellationRequested)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(ct);
                    if(!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out int pid) ||
                       !IsImage(pid,Path.Combine(home,"ZapretUI.exe"))) continue;
                    using var client=Process.GetProcessById(pid);
                    if(client.SessionId==0 || client.HasExited) continue;
                    using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(ct);
                    client.Exited+=(_,_)=>{try{lifetime.Cancel();}catch(ObjectDisposedException){}};
                    client.EnableRaisingEvents=true;
                    await Session(pipe,lists,client.SessionId,lifetime.Token);
                }
                catch(Exception) when(!ct.IsCancellationRequested) { await Task.Delay(100,ct); }
                finally
                {
                    Clean(lists);
                    try {pipe.Disconnect();} catch(InvalidOperationException) {}
                }
            }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) {}
        catch { ExitCode=1; _=Task.Run(Stop); }
    }

    private static void PrepareLists(string folder)
    {
        var security=new DirectorySecurity();
        security.SetAccessRuleProtection(true,false);
        foreach(var type in new[]{WellKnownSidType.LocalSystemSid,WellKnownSidType.BuiltinAdministratorsSid})
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(type,null),
                FileSystemRights.FullControl,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,
                PropagationFlags.None,AccessControlType.Allow));
        SafeFiles.Check(folder);
        if(!Directory.Exists(folder)) new DirectoryInfo(folder).Create(security);
        SafeFiles.RequireProtected(folder);
        new DirectoryInfo(folder).SetAccessControl(security);
    }

    private static void Clean(string lists)
    {
        foreach(var name in BrokerProtocol.ListNames)
            try { File.Delete(Path.Combine(lists,name)); } catch(IOException) {}
        try { AiDesktop.Clear(); } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {}
    }

    internal static void WriteLists(string folder,byte[][] files)
    {
        for(int i=0;i<BrokerProtocol.ListNames.Length;i++)
        {
            var file=Path.Combine(folder,BrokerProtocol.ListNames[i]);
            using var lease=SafeFiles.Guard(file);
            File.Delete(file);
            SafeFiles.Create(file,files[i]);
        }
    }

    internal static async Task Session(Stream pipe,string lists,int session,CancellationToken ct, DnsLease? dnsLease=null)
    {
        var lease = dnsLease ?? DnsLease.SystemLease();
        try { await Serve(pipe,lists,session,ct,lease); }
        finally { lease.Restore(); }
    }

    private static async Task Serve(Stream pipe,string lists,int session,CancellationToken ct,DnsLease lease)
    {
        using var engine=new ServiceEngine(AppContext.BaseDirectory,lists);
        using var tunnel=new TunnelHost();
        var logs=new Queue<string>();
        engine.LogReceived+=line=>{
            lock(logs)
            {
                if(logs.Count>=16) logs.Dequeue();
                logs.Enqueue(line[..Math.Min(line.Length,384)]);
            }
        };
        while(!ct.IsCancellationRequested)
        {
            var q=await BrokerProtocol.Read<BrokerRequest>(pipe,ct);
            string? error=null;
            DnsState? dns=null;
            string? dnsId=null;
            try
            {
                if ((q.Action is Operation.TunnelStart or Operation.AppRouterStart) != (q.Tunnel != null)) throw new InvalidDataException();
                bool dnsOperation = q.Action is Operation.DnsStatus or Operation.DnsEnable or Operation.DnsRestore;
                if (q.DnsId != null && (!dnsOperation || DnsCatalog.Find(q.DnsId) == null))
                    throw new InvalidDataException();
                if (dnsOperation && (q.Plan != null || q.Lists != null || q.Game || q.Telegram || q.Gemini ||
                    q.OpenAI || q.Xray != 0 || (q.Action != Operation.DnsEnable && q.Code != null)))
                    throw new InvalidDataException();
                switch(q.Action)
                {
                    case Operation.Status: break;
                    case Operation.TunnelStart:
                    case Operation.AppRouterStart:
                    {
                        if(q.Xray<=0 || q.Game || q.Telegram || q.Gemini || q.OpenAI ||
                            q.Plan!=null || q.Lists!=null || q.Code!=null)
                            throw new InvalidDataException();
                        VpnTunnel.Validate(q.Tunnel);
                        if (q.Tunnel!.Full != (q.Action == Operation.TunnelStart)) throw new InvalidDataException();
                        if(tunnel.Running) throw new TunnelHost.Failure(VpnTunnel.Busy);
                        using var process=Process.GetProcessById(q.Xray);
                        if(process.SessionId!=session || process.HasExited) throw new UnauthorizedAccessException();
                        string core=RunnerPaths.RuntimePath(AppContext.BaseDirectory);
                        SafeFiles.RequireProtected(Path.Combine(core,q.Tunnel.Full ? "ai" : "bin"));
                        var verified=Path.Combine(RunnerPaths.RuntimePath(ClientPackage.Folder(AppContext.BaseDirectory)),"ai","xray.exe");
                        tunnel.Dispose();
                        await tunnel.StartAsync(q.Tunnel!,process,verified,core,ct);
                        break;
                    }
                    case Operation.TunnelStop:
                        await tunnel.StopAsync(ct);
                        break;
                    case Operation.TunnelStatus:
                        if(!tunnel.Running) error=VpnTunnel.Stopped;
                        else if(!tunnel.RoutesReady) error=VpnTunnel.Routes;
                        break;
                    case Operation.DnsStatus:
                    case Operation.DnsEnable:
                    case Operation.DnsRestore:
                        dns=q.Action switch {
                            Operation.DnsRestore => lease.Restore(),
                            Operation.DnsStatus => lease.Status(),
                            _ when !DnsAdapter.Supported => DnsState.Unsupported,
                            _ when q.Code is { Length: 32 } && Guid.TryParseExact(q.Code,"N",out var adapter)
                                => lease.Enable(adapter, q.DnsId),
                            _ => throw new InvalidDataException()
                        };
                        // Older clients reject unknown JSON fields. Only a picker request
                        // opts in, and the returned ID reflects the lease, not the selection.
                        if (q.DnsId != null) dnsId = lease.ActiveId;
                        break;
                    case Operation.Start:
                        var item=BrokerProtocol.Resolve(q);
                        engine.Stop();
                        WriteLists(lists,q.Lists!);
                        if(engine.Start(item.Args,q.Game,q.Telegram))
                            await engine.WaitForReadyAsync(ct);
                        if(!engine.IsRunning) error=engine.LastError??"Engine failed";
                        break;
                    case Operation.Stop:
                        engine.Stop();
                        foreach(var name in BrokerProtocol.ListNames) File.Delete(Path.Combine(lists,name));
                        break;
                    case Operation.Desktop:
                        ApplyDesktop(q,session);
                        break;
                    case Operation.ClearDesktop:
                        AiDesktop.Clear();
                        break;
                    default: throw new InvalidDataException();
                }
            }
            catch(TunnelHost.Failure failure) { error=failure.Code; }
            catch(Exception ex) when(ex is not OperationCanceledException)
            {
                error=q.Action == Operation.AppRouterStart ? VpnTunnel.AppLaunch :
                    q.Action == Operation.TunnelStart ? VpnTunnel.Launch :
                    ex is AiServices.ConfigError ? ex.Message : "Operation refused by ZapretUI.Network";
            }
            string[] output;
            lock(logs) {output=logs.ToArray(); logs.Clear();}
            await BrokerProtocol.Send(pipe,new BrokerReply(engine.CurrentPid??0,error,engine.ExitCode,output,dns,dnsId),ct);
        }
    }

    private static void ApplyDesktop(BrokerRequest request,int session)
    {
        // Keep the legacy Gemini field readable on the wire, but never install its old routes.
        if(!request.OpenAI || request.Gemini) throw new InvalidDataException();
        var exe=Path.Combine(RunnerPaths.RuntimePath(ClientPackage.Folder(AppContext.BaseDirectory)),"ai","xray.exe");
        using var xray=Process.GetProcessById(request.Xray);
        if(xray.SessionId!=session || !IsImage(request.Xray,exe)) throw new UnauthorizedAccessException();
        string[] names=["chatgpt.com"];
        if(!ListenerOwner.Owns(request.Xray,AiDesktop.For(names).Select(t=>new IPEndPoint(IPAddress.Parse(t.Address),443))) ||
           xray.HasExited) throw new UnauthorizedAccessException();
        AiDesktop.Apply(names);
    }
}
