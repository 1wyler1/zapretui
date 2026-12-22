// Compatibility entry point for shortcuts from earlier installations.
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Principal;
using System.Windows.Forms;

[assembly: AssemblyTitle("ZapretUI Launcher")]
[assembly: AssemblyCompany("1wyler1")]
[assembly: AssemblyVersion("1.1.0.0")]

internal static class Launcher
{
    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            string self = Assembly.GetExecutingAssembly().Location;
            string home = Path.GetDirectoryName(self);
            string marker = Path.Combine(home, "client-location.txt");
            string folder = File.Exists(marker) ? File.ReadAllText(marker).TrimEnd('\r','\n') : home;
            string path = Path.Combine(folder,"ZapretUI.exe");
            if (String.Equals(path,self,StringComparison.OrdinalIgnoreCase)) throw new IOException();
            string options = args.Length==1 && args[0]=="--tray" ? "--tray" : "";
            using (WindowsIdentity id = WindowsIdentity.GetCurrent())
            {
                if (new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator))
                {
                    // Never run a user-writable application with Setup's elevated token.
                    dynamic windows=Activator.CreateInstance(Type.GetTypeFromCLSID(
                        new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"),true));
                    object location=0, root=Type.Missing;
                    int hwnd=0;
                    dynamic desktop=windows.FindWindowSW(ref location,ref root,8,out hwnd,1);
                    if(desktop==null || hwnd==0) return 2;
                    desktop.Document.Application.ShellExecute(path,options,folder,"open",1);
                    return 0;
                }
            }
            Process.Start(new ProcessStartInfo(path, options) {UseShellExecute=false,WorkingDirectory=folder});
            return 0;
        }
        catch (Exception)
        {
            MessageBox.Show("Не удалось открыть ZapretUI. Проверьте папку установки.", "ZapretUI");
            return 1;
        }
    }
}
