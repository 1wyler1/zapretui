using System.IO;
using System.Security.Principal;

namespace ZapretUI.Services;

// This is independent of the installer's on-demand shortcut task.
internal static class LoginTask
{
    private const string Marker = "ZapretUI.8F4E2C91.Login";
    private const int LogonTrigger = 9, ExecAction = 0, InteractiveToken = 3;
    private static string Sid
    {
        get
        {
            using var user = WindowsIdentity.GetCurrent();
            return user.User!.Value;
        }
    }
    private static string Name => "ZapretUI.Login." + Sid;
    private static string Executable => Environment.ProcessPath ?? throw new InvalidOperationException(UiText.Get("Не найден путь к ZapretUI."));

    private static dynamic Connect()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service", true)!;
        dynamic scheduler = Activator.CreateInstance(type)!;
        scheduler.Connect();
        return scheduler;
    }

    private static dynamic? Existing(dynamic root)
    {
        dynamic task;
        try { task = root.GetTask(Name); }
        catch (FileNotFoundException) { return null; }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80070002)) { return null; }
        if ((string?)task.Definition.RegistrationInfo.Source != Marker)
            throw new InvalidOperationException(UiText.Get("Имя задания автозапуска уже занято."));
        return task;
    }

    internal static bool IsEnabled()
    {
        dynamic? task = Existing(Connect().GetFolder(@"\"));
        if (task is null || !(bool)task.Enabled) return false;
        dynamic def = task.Definition;
        return def.Actions.Count == 1 && def.Triggers.Count == 1 && def.Triggers[1].Enabled &&
            def.Triggers[1].Type == LogonTrigger && def.Actions[1].Arguments == "--tray" &&
            string.Equals((string)def.Actions[1].Path, Executable, StringComparison.OrdinalIgnoreCase);
    }

    internal static void SetEnabled(bool enable)
    {
        dynamic scheduler = Connect();
        dynamic root = scheduler.GetFolder(@"\");
        dynamic? existing = Existing(root);
        if (!enable)
        {
            if (existing is not null && string.Equals((string)existing.Definition.Actions[1].Path, Executable,
                StringComparison.OrdinalIgnoreCase)) root.DeleteTask(Name, 0);
            return;
        }
        if (!Path.GetFileName(Executable).Equals("ZapretUI.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(UiText.Get("Для настройки автозапуска откройте ZapretUI.exe."));
        dynamic def = scheduler.NewTask(0);
        def.RegistrationInfo.Source = Marker;
        def.RegistrationInfo.Description = UiText.Get("Запуск выбранной стратегии ZapretUI в трее при входе в Windows.");
        def.Principal.UserId = Sid;
        def.Principal.LogonType = InteractiveToken;
        def.Principal.RunLevel = 1; // The app manifest requires an administrator token.
        def.Settings.DisallowStartIfOnBatteries = false;
        def.Settings.StopIfGoingOnBatteries = false;
        def.Settings.ExecutionTimeLimit = "PT0S";
        def.Settings.MultipleInstances = 2;
        def.Settings.StartWhenAvailable = true;
        dynamic trigger = def.Triggers.Create(LogonTrigger);
        trigger.UserId = Sid;
        dynamic action = def.Actions.Create(ExecAction);
        action.Path = Executable;
        action.WorkingDirectory = AppContext.BaseDirectory;
        action.Arguments = "--tray";
        root.RegisterTaskDefinition(Name, def, existing is null ? 2 : 4, Sid, null, InteractiveToken);
    }
}
