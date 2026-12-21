using System.IO;
using Microsoft.Win32;

namespace ZapretUI.Services;

// HKCU runs with the signed-in user's token. No scheduled task with elevated privileges.
internal static class LoginTask
{
    private const string Key=@"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name="ZapretUI";
    private static string Executable=>Environment.ProcessPath??throw new InvalidOperationException();
    internal static string Command(string path)=>"\""+path+"\" --tray";

    private static string? Existing()
    {
        using var run=Registry.CurrentUser.OpenSubKey(Key);
        return run?.GetValue(Name,null,RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    internal static bool PointsToOtherCopy()=>Existing() is string value &&
        !Command(Executable).Equals(value,StringComparison.OrdinalIgnoreCase);

    internal static bool IsEnabled()=>Command(Executable).Equals(Existing(),StringComparison.OrdinalIgnoreCase);

    internal static void SetEnabled(bool enable)
    {
        using var run=Registry.CurrentUser.CreateSubKey(Key);
        if(!enable)
        {
            if(IsEnabled()) run.DeleteValue(Name,false);
            return;
        }
        if(!Path.GetFileName(Executable).Equals("ZapretUI.exe",StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(UiText.Get("Для настройки автозапуска откройте ZapretUI.exe."));
        run.SetValue(Name,Command(Executable),RegistryValueKind.String);
    }
}
