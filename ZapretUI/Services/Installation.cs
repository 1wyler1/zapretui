using System.IO;

namespace ZapretUI.Services;

internal static class Installation
{
    internal static bool IsInstalled()
    {
        if (File.Exists(Path.Combine(AppContext.BaseDirectory,"unins000.exe"))) return true;
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{8F4E2C91-3B7A-4D62-9A15-7C8E4F12B603}_is1");
            if (key?.GetValue("InstallLocation") is not string root ||
                !File.Exists(Path.Combine(root,"unins000.exe"))) return false;
            string folder = File.ReadAllText(Path.Combine(root,"client-location.txt")).TrimEnd('\r','\n');
            return string.Equals(folder,Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),StringComparison.OrdinalIgnoreCase);
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static int Validate(string path)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || Path.IsPathRooted(path) && path.StartsWith(@"\\") ||
                path.Contains('"') || path.Any(char.IsControl)) return 1;
            var dir = new DirectoryInfo(path);
            if (dir.Parent == null || new DriveInfo(dir.Root.FullName).DriveType != DriveType.Fixed) return 1;
            SafeFiles.Check(dir.FullName);
            var existing = dir;
            while (!existing.Exists) existing = existing.Parent ?? throw new IOException();
            SafeFiles.RequireProtected(existing.FullName);
            if (dir.Exists)
            {
                var pending = new Stack<DirectoryInfo>();
                pending.Push(dir);
                while (pending.Count > 0)
                {
                    foreach (var item in pending.Pop().EnumerateFileSystemInfos())
                    {
                        if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) return 1;
                        SafeFiles.RequireProtected(item.FullName);
                        if (item is DirectoryInfo subdir) pending.Push(subdir);
                    }
                }
            }
            return 0;
        }
        catch { return 1; }
    }

    internal static int RecoverNetwork()
    {
        using var mutex = new Mutex(false,@"Local\ZapretUI.AiRouting");
        try { if (!mutex.WaitOne(0)) return 1; }
        catch (AbandonedMutexException) { }
        int result=0;
        try
        {
            try { AiRouting.Recover(); } catch { result=1; }
            try { AiDesktop.Clear(); } catch { result=1; }
            try { LegacyHosts.CleanLegacyHosts(); } catch { result=1; }
            return result;
        }
        finally { mutex.ReleaseMutex(); }
    }
}
