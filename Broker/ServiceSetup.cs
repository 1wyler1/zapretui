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
            if(args is not (["--prepare",_] or ["--install" or "--remove"])) return 1;
            using var user=WindowsIdentity.GetCurrent();
            if(!new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator)) return 1;
            bool preparing=args[0]=="--prepare";
            if(!preparing)
            {
                SafeFiles.RequireProtected(Environment.ProcessPath!);
            }
            string expected=preparing ? '"'+Path.Combine(Path.GetFullPath(args[1]),"ZapretUI.Service.exe")+'"' : Image;
            using var existing=Registry.LocalMachine.OpenSubKey(Key);
            if(existing!=null)
            {
                if(!expected.Equals(existing.GetValue("ImagePath") as string,StringComparison.OrdinalIgnoreCase) ||
                   existing.GetValue("ZapretOwner") is not string) return 2;
                using var controller=new ServiceController(Name);
                if(controller.Status!=ServiceControllerStatus.Stopped)
                {
                    if(controller.Status!=ServiceControllerStatus.StopPending) controller.Stop();
                    controller.WaitForStatus(ServiceControllerStatus.Stopped,TimeSpan.FromSeconds(18));
                }
            }
            if(args[0]=="--remove")
            {
                if(existing!=null) Configure("delete",Name);
                string folder=Path.Combine(AppContext.BaseDirectory,".engine-lists");
                if(Directory.Exists(folder))
                {
                    SafeFiles.RequireProtected(folder);
                    foreach(string name in BrokerProtocol.ListNames) File.Delete(Path.Combine(folder,name));
                    if(!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
                }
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
            service.Start();
            service.WaitForStatus(ServiceControllerStatus.Running,TimeSpan.FromSeconds(15));
            return 0;
        }
        catch { return 1; }
    }
}
