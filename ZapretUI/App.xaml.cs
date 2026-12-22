using System.Windows;
using System.Security.Principal;

namespace ZapretUI;

public partial class App : Application
{
    // Keep the taskbar group and the Start shortcut created by setup.iss in sync.
    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    private EventWaitHandle? _activate;
    private RegisteredWaitHandle? _listener;
    private EventWaitHandle? _exit;
    private RegisteredWaitHandle? _exitListener;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (SetCurrentProcessExplicitAppUserModelID("1wyler1.ZapretUI") < 0)
            System.Diagnostics.Trace.TraceWarning("Windows could not set the ZapretUI taskbar ID.");
        base.OnStartup(e);
        if (e.Args is ["--check-install",var folder])
        {
            Shutdown(Services.Installation.Validate(folder));
            return;
        }
        if (e.Args is ["--uninstall-network"])
        {
            Shutdown(Services.Installation.RecoverNetwork());
            return;
        }
        bool background = e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase);
        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            try
            {
                if (e.Args.Contains("--standard")) throw new InvalidOperationException();
                Services.DesktopShell.LaunchStandard(background);
            }
            catch
            {
                MessageBox.Show("Запустите ZapretUI без прав администратора.\nStart ZapretUI as a standard user.","ZapretUI");
            }
            Shutdown();
            return;
        }
        _activate = new EventWaitHandle(false, EventResetMode.AutoReset,
            @"Local\ZapretUI.8F4E2C91.Activate", out bool first);
        if (!first)
        {
            if (!background) _activate.Set();
            Shutdown();
            return;
        }

        try { Services.UserDataPaths.Migrate(); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            System.Windows.MessageBox.Show(
                "Не удалось перенести настройки в папку 1wyler1. Проверьте доступ к AppData и повторите запуск.\n" +
                "Could not migrate settings to 1wyler1. Check AppData access and retry.\n\n" + ex.Message,
                "ZapretUI", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(1);
            return;
        }
        Services.GitHubUpdates.CleanUp();
        var settings = Services.AppSettings.Load();
        UiText.SetLanguage(settings.Language);
        var window = new MainWindow(settings);
        MainWindow = window;
        _listener = ThreadPool.RegisterWaitForSingleObject(_activate, (_, _) =>
            Dispatcher.InvokeAsync(() => { if (MainWindow == window) window.RestoreFromTray(); }),
            null, Timeout.Infinite, false);
        _exit = new EventWaitHandle(false,EventResetMode.AutoReset,Services.BrokerProtocol.ExitEvent(Environment.ProcessId));
        _exitListener = ThreadPool.RegisterWaitForSingleObject(_exit, (_, _) =>
            Dispatcher.InvokeAsync(() => { if (MainWindow == window) window.RequestExit(); }),
            null, Timeout.Infinite, false);
        window.StartDesktop(background);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _exitListener?.Unregister(null);
        _exit?.Dispose();
        _listener?.Unregister(null);
        _activate?.Dispose();
        base.OnExit(e);
    }
}
