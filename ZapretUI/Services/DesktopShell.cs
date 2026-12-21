using System.IO;

namespace ZapretUI.Services;

internal static class DesktopShell
{
    internal static void LaunchStandard(bool tray) =>
        Resolve().ShellExecute(Environment.ProcessPath!,tray ? "--standard --tray" : "--standard","","open",1);

    internal static void OpenTelegram() =>
        Open($"tg://socks?server=127.0.0.1&port={TelegramWsProxy.DefaultPort}");

    internal static void OpenLists(string folder)
    {
        using var lease = SafeFiles.Guard(Path.Combine(folder,"list-general-user.txt"));
        Open(Path.GetFullPath(folder));
    }

    private static void Open(string target) => Resolve().ShellExecute(target,"","","open",1);

    internal static dynamic Resolve()
    {
        // Ask the interactive Explorer desktop to launch its registered handler.
        // Never fall back to executing it with the UI's administrator token.
        var type = Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"),true)!;
        dynamic windows = Activator.CreateInstance(type)!;
        object location = 0, root = Type.Missing;
        int hwnd = 0;
        dynamic desktop = windows.FindWindowSW(ref location,ref root,8,out hwnd,1);
        if (desktop == null || hwnd == 0) throw new IOException("Windows Explorer");
        return desktop!.Document.Application;
    }
}
