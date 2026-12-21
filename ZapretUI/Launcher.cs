// Compiled independently for the Windows .NET Framework. No runtime files beside the launcher.
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Principal;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("ZapretUI Launcher")]
[assembly: AssemblyCompany("1wyler1")]
[assembly: AssemblyVersion("1.0.0.0")]

internal static class Launcher
{
    const string Registration = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{8F4E2C91-3B7A-4D62-9A15-7C8E4F12B603}_is1";
    const string Name = "ZapretUI.exe";

    internal static string Target(string folder, string self)
    {
        if (String.IsNullOrEmpty(folder) || !Path.IsPathRooted(folder)) throw new IOException();
        string path = Path.GetFullPath(Path.Combine(folder, Name));
        if (String.Equals(path, self, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new IOException();
        return path;
    }

    internal static void Place(string folder, string self, bool migrate)
    {
        if (String.IsNullOrWhiteSpace(folder) ||
            !(folder.StartsWith(@"\\", StringComparison.Ordinal) ||
              (folder.Length >= 3 && folder[1] == ':' && (folder[2] == '\\' || folder[2] == '/'))))
            throw new IOException();
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, Name);
        if (File.Exists(path))
        {
            // Old published apps are native single-file hosts. Read metadata without loading them.
            if (migrate && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
            {
                FileVersionInfo old = FileVersionInfo.GetVersionInfo(path);
                if (old.ProductName == "ZapretUI" && old.OriginalFilename == "ZapretUI.dll")
                {
                    string staged = Path.Combine(folder, "ZapretUI-" + Guid.NewGuid().ToString("N") + ".tmp");
                    File.Copy(self, staged, false);
                    try { File.Replace(staged, path, null); }
                    finally { File.Delete(staged); }
                    return;
                }
            }
            AssemblyName own = AssemblyName.GetAssemblyName(self);
            AssemblyName prior = AssemblyName.GetAssemblyName(path);
            if (prior.Name == "ZapretUI.Launcher" && prior.FullName == own.FullName) return;
            throw new IOException();
        }
        File.Copy(self, path, false);
    }

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            string self = Assembly.GetExecutingAssembly().Location;
            if (args.Length == 2 && (args[0] == "--place" || args[0] == "--migrate" || args[0] == "--user-place" || args[0] == "--user-migrate"))
            {
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                    if (new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator))
                    {
                        // Legacy updaters start setup via runas. Delegate user-folder writes to Explorer.
                        if (args[0] == "--user-place" || args[0] == "--user-migrate" ||
                            args[1].Contains("\"") || Path.GetFileName(self) != "ZapretUI.Launcher.exe") return 2;
                        dynamic windows = Activator.CreateInstance(Type.GetTypeFromCLSID(
                            new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"), true));
                        object location = 0, root = Type.Missing;
                        int hwnd = 0;
                        dynamic desktop = windows.FindWindowSW(ref location, ref root, 8, out hwnd, 1);
                        if (desktop == null || hwnd == 0) return 2;
                        string destination = args[1].EndsWith("\\") ? args[1] + "\\" : args[1];
                        desktop.Document.Application.ShellExecute(self,
                            "--user-" + args[0].Substring(2) + " \"" + destination + "\"", Path.GetDirectoryName(self), "open", 1);
                        return 0;
                    }
                Place(args[1] == "desktop" ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) : args[1], self, args[0] == "--migrate" || args[0] == "--user-migrate");
                return 0;
            }
            using (RegistryKey key = Registry.LocalMachine.OpenSubKey(Registration))
            {
                string path = Target(key == null ? null : key.GetValue("InstallLocation") as string, self);
                Process.Start(new ProcessStartInfo(path, args.Length == 1 && args[0] == "--tray" ? "--tray" : "")
                    { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path) });
            }
            return 0;
        }
        catch (Exception)
        {
            if (args.Length == 0)
                MessageBox.Show("Не удалось открыть ZapretUI. Установите программу заново или удалите этот файл запуска.", "ZapretUI");
            return 1;
        }
    }
}
