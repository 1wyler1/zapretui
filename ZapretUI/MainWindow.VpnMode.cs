using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ZapretUI.Services;

namespace ZapretUI;

public partial class MainWindow
{
    // A user disconnect supersedes pending recovery, even when the new connection fails later.
    private long _vpnUserAction;
    private bool VpnFullMode => _settings?.VpnFullTunnel==true;
    private bool VpnHasApps => _settings?.VpnApplications is { Length:>0 };
    private bool HasVpnSelection => VpnFullMode || VpnHasApps || Selection().Length>0 || _customSites.Length>0;
    private bool VpnEditBusy => NetworkCheckBusy || _aiTask!=null || _subscriptionTask!=null || ServerSwitchBusy || ServerSpeedBusy || _exiting;
    private static string VpnText(string ru,string en) => UiText.English ? en : ru;
    private string VpnConnectHint => VpnFullMode
        ? VpnText("Нажмите «Подключить», чтобы включить VPN для всей системы.", "Select Connect to use the VPN system-wide.")
        : VpnText("Выберите сервисы, группы сайтов или приложения и нажмите «Подключить».","Choose services, site groups or apps, then click Connect.");
    private string AppsLabel => UiText.Get("Приложения")+" · "+(_settings.VpnApplications?.Length ?? 0);
    private sealed record AppEntry(string Name,string Path);
    private readonly List<string> _editApps = new();

    private void UpdateVpnModeControls()
    {
        if (_settings==null || VpnFull==null || OpenVpnApps==null) return;
        bool full=VpnFullMode;
        void Paint(Button button,bool selected)
        {
            button.IsEnabled=!VpnEditBusy;
            button.SetResourceReference(BackgroundProperty,selected ? "ThemeTint" : "ThemePanel");
            button.Foreground=selected ? Accent : TelemetryGray;
            button.BorderBrush=selected ? Accent : Brushes.Transparent;
            button.FontWeight=selected ? FontWeights.SemiBold : FontWeights.Normal;
        }
        Paint(VpnSelective,!full);
        Paint(VpnFull,full);
        SelectiveModeInfo.Visibility=full ? Visibility.Collapsed : Visibility.Visible;
        FullModeInfo.Visibility=full ? Visibility.Visible : Visibility.Collapsed;
        OpenVpnApps.IsEnabled=OpenVpnSites.IsEnabled=!full && !VpnEditBusy;
        VpnAppAction.Text=VpnHasApps ? AppsLabel : UiText.Get("Добавить EXE");
        if(_tunnel?.Running==true && !ServerSwitchBusy)
            GeminiState.Text=full ? UiText.Get("Полный VPN") : UiText.Get("Подключено");
        else if(!VpnEditBusy)
            GeminiState.Text=full ? UiText.Get("Полный VPN") : UiText.Get("Для сайтов и программ");
    }

    private async void VpnMode_Click(object sender,RoutedEventArgs e)
    {
        bool full=sender==VpnFull;
        if(VpnEditBusy || full==VpnFullMode) return;
        bool connected=_tunnel?.Running==true;
        if(connected)
        {
            string note=full
                ? VpnText("Переподключить VPN для всех программ Windows? Интернет-трафик TCP и UDP пойдёт через сервер. Связь кратко прервётся.",
                    "Reconnect for all Windows programs? TCP and UDP internet traffic will use this server. Your connection will pause briefly.")
                : !VpnHasApps && Selection().Length==0 && _customSites.Length==0
                ? VpnText("Нет выбранных сервисов и приложений. Отключить VPN и вернуться к выборочному режиму?",
                    "No services or apps are selected. Disconnect and switch to Selective?")
                : VpnText("Переподключить VPN только для выбранных сайтов, сервисов и приложений? Остальной трафик пойдёт напрямую.",
                    "Reconnect VPN for selected sites, services and apps only? Other traffic will connect directly.");
            if(MessageBox.Show(this,note,"VPN",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
        }
        _settings.VpnFullTunnel=full;
        if(!_settings.Save())
        {
            _settings.VpnFullTunnel=!full;
            AiMessage(UiText.Get("Не удалось сохранить выбор."),true);
            return;
        }
        UpdateVpnModeControls();
        if(connected)
        {
            long action = ++_vpnUserAction;
            await ReapplyVpnSelectionAsync();
            if(action == _vpnUserAction && !_exiting && HasVpnSelection && _tunnel==null && _aiTask==null)
            {
                _settings.VpnFullTunnel=!full;
                bool saved=_settings.Save();
                UpdateVpnModeControls();
                if(_profile!=null) await ConnectAiAsync();
                if(_tunnel?.Running==true)
                    AiMessage(VpnText("Смена режима не удалась. Прежнее подключение восстановлено.",
                        "Mode change failed. Restored your previous connection.")+(saved ? "" : " "+UiText.Get("Не удалось сохранить выбор.")),true);
            }
        }
        else AiMessage(_profile==null ? UiText.Get("Добавьте профиль для подключения.") : VpnConnectHint);
    }

    private async Task ReapplyVpnSelectionAsync()
    {
        await DisconnectAiAsync();
        if(_exiting) return;
        if(!HasVpnSelection)
        {
            AiMessage(VpnText("Список пуст. VPN отключён.","Nothing selected. VPN disconnected."));
            return;
        }
        if(_profile!=null) await ConnectAiAsync();
        else AiMessage(UiText.Get("Добавьте профиль для подключения."),true);
    }

    private void OpenVpnApps_Click(object sender,RoutedEventArgs e)
    {
        if(!VpnEditBusy && !VpnFullMode) ShowAiPage(VpnAppsPage);
    }

    private bool AppsChanged => !_editApps.SequenceEqual(_settings.VpnApplications??[],StringComparer.OrdinalIgnoreCase);
    private bool CanLeaveVpnApps() => !AppsChanged || MessageBox.Show(this,
        VpnText("Закрыть список приложений без сохранения?","Discard changes to the application list?"),"VPN",
        MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)==MessageBoxResult.Yes;

    private void PrepareVpnApps()
    {
        _editApps.Clear();
        _editApps.AddRange(_settings.VpnApplications??[]);
        RefreshVpnApps();
    }

    private void RefreshVpnApps()
    {
        VpnAppCount.Text=$"{UiText.Get("Приложения")}  ·  {_editApps.Count}/{VpnTunnel.MaxApps}";
        VpnAppsList.ItemsSource=_editApps.Select(path=>new AppEntry(Path.GetFileName(path),path)).ToArray();
        NoVpnApps.Visibility=_editApps.Count==0 ? Visibility.Visible : Visibility.Collapsed;
        AddVpnApp.IsEnabled=_editApps.Count<VpnTunnel.MaxApps;
        SaveVpnApps.Content=!AppsChanged ? UiText.Get("Готово") : _tunnel?.Running!=true ? UiText.Get("Сохранить выбор") :
            _editApps.Count==0 && Selection().Length==0 && _customSites.Length==0 ? UiText.Get("Сохранить и отключить VPN") :
            UiText.Get("Сохранить и переподключить VPN");
        AiDetail.Foreground=TelemetryGray;
        AiDetail.Text=VpnText("Выбор действует по пути к EXE. Если программа подключается через отдельный процесс, добавьте и его.",
            "Apps are matched by EXE path. If an app connects through a separate process, add that too.");
    }

    private void AddVpnApp_Click(object sender,RoutedEventArgs e)
    {
        if(VpnEditBusy) return;
        var dialog=new Microsoft.Win32.OpenFileDialog {
            Title=UiText.Get("Приложения Windows"),Filter=UiText.Get("Файл приложения")+" (*.exe)|*.exe",
            Multiselect=true,CheckFileExists=true,CheckPathExists=true
        };
        if(dialog.ShowDialog(this)!=true || VpnEditBusy) return;
        int skipped=0;
        foreach(var path in dialog.FileNames)
        {
            if(_editApps.Count>=VpnTunnel.MaxApps || !VpnTunnel.ValidApp(path) ||
                _editApps.Contains(path,StringComparer.OrdinalIgnoreCase)){skipped++;continue;}
            _editApps.Add(path);
        }
        RefreshVpnApps();
        if(skipped>0)
        {
            AiDetail.Foreground=Amber;
            AiDetail.Text=VpnText($"Пропущено {skipped}. Выберите разные локальные EXE, кроме компонентов ZapretUI. Максимум 32 программы.",
                $"Skipped {skipped}. Choose distinct local EXEs other than ZapretUI components. Limit 32 apps.");
        }
    }

    private void RemoveVpnApp_Click(object sender,RoutedEventArgs e)
    {
        if(VpnEditBusy || sender is not Button {Tag:string path})return;
        _editApps.Remove(path);
        RefreshVpnApps();
    }

    private async void SaveVpnApps_Click(object sender,RoutedEventArgs e)
    {
        if(VpnEditBusy || VpnFullMode) return;
        bool changed=AppsChanged;
        if(changed)
        {
            var old=_settings.VpnApplications;
            _settings.VpnApplications=VpnTunnel.LoadApps(_editApps.ToArray());
            if(!_settings.Save())
            {
                _settings.VpnApplications=old;
                AiMessage(UiText.Get("Не удалось сохранить выбор."),true);
                return;
            }
        }
        ShowAiPage(AiHome);
        if(changed && _tunnel?.Running==true) await ReapplyVpnSelectionAsync();
        else AiMessage(_tunnel?.Running==true ? UiText.Get("Подключено") :
            VpnText("Для применения списка подключите VPN.","Connect the VPN to use your selection."));
    }
}
