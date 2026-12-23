using System.Windows;
using ZapretUI.Services;

namespace ZapretUI;

public partial class MainWindow
{
    private string[] _customSites = [];
    private string CustomLabel => (UiText.English ? "VPN sites" : "Сайты через VPN") + $" · {_customSites.Length}";

    private void RefreshVpnSiteAction()
    {
        VpnSiteAction.Text = _customSites.Length > 0
            ? (UiText.English ? $"Domains · {_customSites.Length}" : $"Доменов · {_customSites.Length}")
            : UiText.Get("Добавить домен");
    }

    private void UpdateVpnSaveLabel()
    {
        bool active = _tunnel?.Running == true;
        bool empty = string.IsNullOrWhiteSpace(VpnSiteInput.Text) && Selection().Length == 0;
        SaveVpnSites.Content = !active ? UiText.Get("Сохранить список")
            : empty ? UiText.Get("Сохранить и отключить VPN") : UiText.Get("Сохранить и переподключить VPN");
    }

    private void OpenVpnSites_Click(object sender,RoutedEventArgs e)
    {
        ShowAiPage(VpnSitesPage);
        VpnSiteInput.Text=string.Join(Environment.NewLine,_customSites);
        VpnSiteInput.CaretIndex=VpnSiteInput.Text.Length;
        VpnSiteInput.Focus();
        AiDetail.Foreground=TelemetryGray;
        UpdateVpnSaveLabel();
        ShowVpnSiteHint();
    }

    private void ShowVpnSiteHint()
    {
        AiDetail.Text=!VpnSites.TryParse(VpnSiteInput.Text,out var custom,out _) || !VpnSites.IncludesTwitch(custom)
            ? UiText.Get("Чтобы удалить сайт, сотрите строку и сохраните список.")
            : UiText.English
            ? "For twitch.tv, the VPN also covers the player and stream servers. Remove the line to disable these routes."
            : "Для twitch.tv через VPN также пойдут плеер и трансляции. Чтобы убрать эти маршруты, удалите строку и сохраните список.";
    }

    private async void SaveVpnSites_Click(object sender,RoutedEventArgs e)
    {
        if(_aiTask!=null || _subscriptionTask!=null) return;
        if(!VpnSites.TryParse(VpnSiteInput.Text,out var next,out int error))
        {
            AiDetail.Foreground=Amber;
            AiDetail.Text=error<0 ? UiText.Get("В списке может быть до 100 доменов.")
                : UiText.English ? $"Line {error} · Enter a domain or a website URL." : $"Строка {error} · Введите домен или ссылку на сайт.";
            VpnSiteInput.Focus();
            return;
        }
        if (_customSites.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(next))
        {
            ShowAiPage(AiHome);
            return;
        }
        bool connected = _tunnel?.Running == true;
        var previous=_settings.VpnCustomDomains;
        _settings.VpnCustomDomains=next;
        if(!_settings.Save())
        {
            _settings.VpnCustomDomains=previous;
            AiMessage(UiText.Get("Не удалось сохранить список сайтов."),true);
            return;
        }
        _customSites=next;
        RefreshVpnSiteAction();
        ShowAiPage(AiHome);
        if (!connected)
        {
            AiMessage(CustomLabel+UiText.Get(". Подключите VPN, чтобы применить список."));
            return;
        }
        // Xray reads the routing rules on startup. Restart only after saving succeeded.
        DisconnectAi();
        if (_customSites.Length == 0 && Selection().Length == 0) return;
        if (_profile == null)
        {
            AiMessage(UiText.Get("Добавьте профиль для подключения."), true);
            return;
        }
        await ConnectAiAsync();
    }
}
