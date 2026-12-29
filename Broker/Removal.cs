using System.ComponentModel;
using System.Diagnostics;
using System.ServiceProcess;
using Microsoft.Win32;

namespace ZapretUI.Services;

internal static class Removal
{
    // Use the registered client path, not just a common process name. Never kill a
    // process discovered by enumeration. The UI and the service own their children.
    internal static bool WaitForImage(string executable, bool requestClose, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        var matches = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable));
        try
        {
            foreach (var process in matches)
            {
                if (process.Id == Environment.ProcessId || !NetworkService.IsImage(process.Id,executable)) continue;
                try
                {
                    if (process.HasExited) continue;
                    if (requestClose)
                    {
                        using var caller=Process.GetCurrentProcess();
                        if (process.SessionId != caller.SessionId) return false;
                        if (EventWaitHandle.TryOpenExisting(BrokerProtocol.ExitEvent(process.Id), out var signal))
                        {
                            using (signal) signal.Set();
                        }
                        else if (!process.HasExited) return false;
                    }
                    if (!process.WaitForExit((int)Math.Max(0,deadline - Environment.TickCount64))) return false;
                }
                catch (InvalidOperationException) when (!NetworkService.IsImage(process.Id,executable)) { }
            }
            return true;
        }
        finally { foreach (var process in matches) process.Dispose(); }
    }

    internal static bool CloseClient(string home) =>
        WaitForImage(Path.Combine(ClientPackage.Folder(home),"ZapretUI.exe"),true,15000);

    internal static bool WaitForWorkers(string home) =>
        WaitForImage(Path.Combine(home,"ZapretUI.Service.exe"),false,5000) &&
        WaitForImage(Path.Combine(RunnerPaths.RuntimePath(home),"bin","winws2.exe"),false,4000) &&
        WaitForImage(Path.Combine(RunnerPaths.RuntimePath(home),"bin",VpnTunnel.AppBinary),false,4000) &&
        WaitForImage(Path.Combine(RunnerPaths.RuntimePath(ClientPackage.Folder(home)),"ai","xray.exe"),false,4000);

    internal static bool IsOwnDriver(string home, string? image)
    {
        if (string.IsNullOrWhiteSpace(image)) return false;
        if (image.StartsWith(@"\??\",StringComparison.Ordinal)) image = image[4..];
        string expected=Path.Combine(RunnerPaths.RuntimePath(home),"bin","WinDivert64.sys");
        return image.Equals(expected,StringComparison.OrdinalIgnoreCase);
    }

    internal static void ReleaseDriver(string home)
    {
        // WinDivert may be shared or already marked for removal. Only request a
        // normal stop for our verified driver. Never delete a global driver service.
        try
        {
            using var key=Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\WinDivert");
            if (key == null || !IsOwnDriver(home,key.GetValue("ImagePath") as string)) return;
            string runtime=RunnerPaths.RuntimePath(home);
            SafeFiles.RequireProtected(Path.Combine(runtime,"bin","WinDivert64.sys"));
            using (RuntimeIntegrity.Verify(runtime)) { }
            using var driver=new ServiceController("WinDivert");
            if (driver.ServiceType != ServiceType.KernelDriver || driver.Status != ServiceControllerStatus.Running ||
                !driver.CanStop || !IsOwnDriver(home,key.GetValue("ImagePath") as string)) return;
            driver.Stop(false);
            driver.WaitForStatus(ServiceControllerStatus.Stopped,TimeSpan.FromSeconds(4));
        }
        catch(Exception ex) when(ex is IOException or InvalidOperationException or Win32Exception or
            UnauthorizedAccessException or System.ServiceProcess.TimeoutException)
        {
            // Inno Setup queues a locked driver file for removal on restart.
        }
    }
}
