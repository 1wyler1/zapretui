using System.Diagnostics;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32;

namespace ZapretUI.Services;

internal static class ServiceSetup
{
    private const string Name=BrokerProtocol.ServiceName;
    private const string Key=@"SYSTEM\CurrentControlSet\Services\"+Name;
    private static string Image=>'"'+Path.Combine(AppContext.BaseDirectory,"ZapretUI.Service.exe")+'"';

    internal static SecurityIdentifier Owner()
    {
        using var key=Registry.LocalMachine.OpenSubKey(Key) ?? throw new IOException();
        return new SecurityIdentifier((string)key.GetValue("ZapretOwner")!);
    }

    private static void Configure(params string[] args)
    {
        var info=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"sc.exe"))
            {UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=Environment.SystemDirectory};
        foreach(string a in args) info.ArgumentList.Add(a);
        using var tool=Process.Start(info) ?? throw new IOException();
        if(!tool.WaitForExit(15000) || tool.ExitCode!=0) throw new IOException();
    }

    private static void StartAndWait(ServiceController service)
    {
        service.Refresh();
        if (service.Status == ServiceControllerStatus.Stopped) service.Start();
        service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
    }

    // Called only for an existing installation whose registered image and owner
    // were checked. Do not wake a service the user had stopped before setup.
    internal static int StopAndRecoverDns(ServiceControllerStatus initial, Action stop,
        Action waitStopped, Func<DnsState> restore, Action restart)
    {
        if (initial != ServiceControllerStatus.Stopped)
        {
            if (initial != ServiceControllerStatus.StopPending) stop();
            waitStopped();
        }
        if (restore() != DnsState.RestorePending) return 0;
        if (initial != ServiceControllerStatus.Running) return 7;
        try { restart(); return 5; }
        catch { return 6; }
    }

    private static int Main(string[] args)
    {
        try
        {
            if(args.Length==0)
            {
                using var instance=new NetworkService();
                ServiceBase.Run(instance);
                return 0;
            }
            if(args is ["--legacy-launcher",var legacyFolder])
                return ClientPackage.IsLegacyLauncher(legacyFolder) ? 0 : 1;
            if(args[0] is "--probe-client" or "--deploy-client") return ClientPackage.Run(args);
            if(args is not (["--prepare" or "--inventory",_] or ["--install" or "--remove" or "--close-client"])) return 1;
            using var user=WindowsIdentity.GetCurrent();
            if(!new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator)) return 1;
            bool preparing=args[0]=="--prepare";
            if(!preparing)
            {
                SafeFiles.RequireProtected(Environment.ProcessPath!);
                if (args[0]=="--close-client")
                    return Removal.CloseClient(AppContext.BaseDirectory) ? 0 : 3;
                if (args[0]=="--inventory")
                {
                    ClientPackage.Inventory(AppContext.BaseDirectory,ClientPackage.Validate(args[1],AppContext.BaseDirectory),pending:true);
                    return 0;
                }
            }
            if(args[0]=="--remove" && !Removal.WaitForImage(
                Path.Combine(ClientPackage.Folder(AppContext.BaseDirectory),"ZapretUI.exe"),false,2000)) return 3;
            string expected=preparing ? '"'+Path.Combine(Path.GetFullPath(args[1]),"ZapretUI.Service.exe")+'"' : Image;
            using var existing=Registry.LocalMachine.OpenSubKey(Key);
            if(existing!=null)
            {
                if(!expected.Equals(existing.GetValue("ImagePath") as string,StringComparison.OrdinalIgnoreCase) ||
                   existing.GetValue("ZapretOwner") is not string) return 2;
                using var controller=new ServiceController(Name);
                int recovery = StopAndRecoverDns(controller.Status, () => controller.Stop(false),
                    () => controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(18)),
                    () => DnsLease.SystemLease().Restore(), () => StartAndWait(controller));
                if (recovery != 0) return recovery;
            }
            if(args[0]=="--remove")
            {
                if(!Removal.WaitForWorkers(AppContext.BaseDirectory)) return 4;
                Removal.ReleaseDriver(AppContext.BaseDirectory);
                int cleanup=ClientCleanup.RemoveRegistered(AppContext.BaseDirectory);
                if(cleanup!=0) return cleanup;
                string folder=Path.Combine(AppContext.BaseDirectory,".engine-lists");
                if(Directory.Exists(folder))
                {
                    SafeFiles.RequireProtected(folder);
                    foreach(string name in BrokerProtocol.ListNames) File.Delete(Path.Combine(folder,name));
                    if(!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
                }
                if(existing!=null) Configure("delete",Name);
                return 0;
            }
            if(args[0]=="--prepare") return 0;
            if(existing==null)
            {
                Configure("create",Name,"type=","own","binPath=",Image,"start=","auto","DisplayName=","ZapretUI Network");
                using var key=Registry.LocalMachine.OpenSubKey(Key,true) ?? throw new IOException();
                key.SetValue("ZapretOwner",user.User!.Value);
            }
            using var service=new ServiceController(Name);
            StartAndWait(service);
            return 0;
        }
        catch { return 1; }
    }
}
