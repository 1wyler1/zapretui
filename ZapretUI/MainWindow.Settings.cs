using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace ZapretUI;

public partial class MainWindow
{
    private void InitializePreferences()
    {
        if (!_settings.ShowIntro) Intro.Visibility = Visibility.Collapsed;
        CreateThemeChoices();
        DisplayPreferences();
    }

    private void TabSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (GuideLayer.Visibility == Visibility.Visible) CloseGuide();
        SwitchTab(RightTab.Settings);
    }

    private void Section_Checked(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) ShowSection();
    }

    private void ShowSection()
    {
        UpdatesPage.Visibility = UpdatesChoice.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SettingsScroll.ScrollToHome();
        HealthPage.Visibility = HealthChoice.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SaveHint.Visibility = HealthChoice.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
        if (HealthChoice.IsChecked == true) RefreshHealth(false);
        else _healthTask?.Cancel();
        GeneralPage.Visibility = GeneralChoice.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        LookPage.Visibility = LookChoice.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        AboutPage.Visibility = AboutChoice.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        LicensePage.Visibility = Visibility.Collapsed;
        LicenseBody.Clear();
        SystemPage.Visibility = SystemChoice.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowLicense_Click(object sender, RoutedEventArgs e)
    {
        var file = sender == NoticesButton ? "THIRD_PARTY_NOTICES.md"
            : sender == LicensesButton ? "THIRD_PARTY_LICENSES.txt" : "LICENSE";
        LicenseTitle.Text = ((Button)sender).Content.ToString();
        try
        {
            string body = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, file));
            if (sender == NoticesButton)
            {
                const string heading = "## English · ";
                int split = body.IndexOf(heading, StringComparison.Ordinal);
                if (split >= 0)
                    body = UiText.English ? body[(split + heading.Length)..] : body[..split];
                body = System.Text.RegularExpressions.Regex.Replace(
                    body.Replace("**", "").Replace("## ", "").Replace("# ", "").ReplaceLineEndings("\n").Replace("\n- ", "\n\n• "),
                    @"\[([^\]\r\n]+)\]\(([^)\r\n]+)\)", "$1 ($2)", System.Text.RegularExpressions.RegexOptions.NonBacktracking);
            }
            LicenseBody.Text = body;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LicenseBody.Text = UiText.Get("Не удалось открыть файл лицензии. Проверьте установку ZapretUI.") + " " + file;
        }
        AboutPage.Visibility = Visibility.Collapsed;
        LicensePage.Visibility = Visibility.Visible;
        SettingsScroll.ScrollToHome();
        LicenseBody.ScrollToHome();
        LicenseBody.Focus();
    }

    private void CloseLicense_Click(object sender, RoutedEventArgs e) => ShowSection();

    private void LoginPref_Click(object sender, RoutedEventArgs e) => ChangeLogin(LoginPref.IsChecked == true);
    private void VideoRelayPref_Click(object sender, RoutedEventArgs e) => ToggleVideoRelay();

    private void Language_Click(object sender, RoutedEventArgs e)
    {
        if (!_isLoaded) return;
        var previous = _settings.Language;
        _settings.Language = EnglishPref.IsChecked == true ? "en" : "ru";
        if (_settings.Language == previous) return;
        bool saved = _settings.Save();
        if (!saved) _settings.Language = previous;
        else RefreshReleaseNotes();
        DisplayPreferences();
        SaveHint.Text = saved ? UiText.Get("Изменения сохранены") : UiText.Get("Не удалось сохранить");
        SaveHint.Foreground = saved ? Accent : Amber;
    }

    private void DisplayPreferences()
    {
        bool english = _settings.Language == "en";
        RussianPref.IsChecked = !english;
        EnglishPref.IsChecked = english;
        LanguageHint.Text = english == UiText.English
            ? UiText.Get("Язык изменится при следующем запуске.")
            : english ? "Restart ZapretUI to apply English." : "Перезапустите ZapretUI для перехода на русский.";
        AutoAiPref.IsChecked = _settings.AiAutoConnect;
        FeedOff.IsChecked = _settings.FeedRefreshHours == 0;
        FeedHourly.IsChecked = _settings.FeedRefreshHours == 1;
        FeedDaily.IsChecked = _settings.FeedRefreshHours == 24;
        TrayPref.IsChecked = _settings.MinimizeToTray;
        AlertsPref.IsChecked = _settings.BackgroundAlerts;
        VideoRelayPref.IsChecked = _settings.YouTubeRelayEnabled;
        VideoRelayPref.IsEnabled = !_isBenchmarking;
        IntroPref.IsChecked = _settings.ShowIntro;
        WavesPref.IsChecked = _settings.AnimateWaves;
        ApplyTheme(_settings.Theme);
        MinimizeWindow.ToolTip = _settings.MinimizeToTray ? UiText.Get("Свернуть в трей") : UiText.Get("Свернуть на панель задач");
        SignalWave.MotionEnabled = _settings.AnimateWaves;
        AiWave.MotionEnabled = _settings.AnimateWaves;
        PanelWave.MotionEnabled = _settings.AnimateWaves;
    }

    private void Preference_Click(object sender, RoutedEventArgs e)
    {
        if (!_isLoaded) return;
        var previousHours = _settings.FeedRefreshHours;
        var old = (_settings.MinimizeToTray, _settings.BackgroundAlerts, _settings.ShowIntro,
                   _settings.AnimateWaves, _settings.Theme, _settings.AiAutoConnect, _settings.FeedRefreshHours);
        _settings.AiAutoConnect = AutoAiPref.IsChecked == true;
        _settings.FeedRefreshHours = FeedHourly.IsChecked == true ? 1 : FeedDaily.IsChecked == true ? 24 : 0;
        _settings.MinimizeToTray = TrayPref.IsChecked == true;
        _settings.BackgroundAlerts = AlertsPref.IsChecked == true;
        _settings.ShowIntro = IntroPref.IsChecked == true;
        _settings.AnimateWaves = WavesPref.IsChecked == true;
        _settings.Theme = (string)ThemeOptions.Children.OfType<RadioButton>().First(c => c.IsChecked == true).Tag;
        // Only persist preferences here. A benchmark can temporarily select another strategy.
        bool saved = _settings.Save();
        if (!saved)
        {
            (_settings.MinimizeToTray, _settings.BackgroundAlerts, _settings.ShowIntro,
             _settings.AnimateWaves, _settings.Theme, _settings.AiAutoConnect, _settings.FeedRefreshHours) = old;
            AppendLog(UiText.Get("[Настройки] Не удалось сохранить изменения. Проверьте права доступа."));
        }
        DisplayPreferences();
        if (previousHours != _settings.FeedRefreshHours) ConfigureSubscriptionTimer();
        SaveHint.Text = saved ? UiText.Get("Изменения сохранены") : UiText.Get("Не удалось сохранить");
        SaveHint.Foreground = saved ? Accent : Amber;
    }

    private void CheckFiles_Click(object sender, RoutedEventArgs e)
    {
        var paths = Services.HealthCheck.Required;
        var missing = Services.HealthCheck.Missing(_runner.CoreDir);
        ComponentHint.Text = missing.Length == 0 ? UiText.Format($"Все файлы на месте ({paths.Length} из {paths.Length}).")
            : UiText.Format($"Не найдено файлов — {missing.Length}. Подробности в журнале.");
        ComponentHint.Foreground = missing.Length == 0 ? Accent : Amber;
        AppendLog(UiText.Get("[Система] ") + (missing.Length == 0 ? ComponentHint.Text
            : UiText.Get("Отсутствуют файлы ") + string.Join(", ", missing)));
    }

    private void ResetPrefs_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, UiText.Format($"Восстановить заставку, движение волн, тему «{Themes[Services.AppSettings.DefaultTheme].Name}», сворачивание в трей и уведомления?\n\nАвтозапуск, настройки AI Services, стратегии, домены и VPN-профили сохранятся."),
                UiText.Get("Сброс настроек"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        TrayPref.IsChecked = AlertsPref.IsChecked = IntroPref.IsChecked = WavesPref.IsChecked = true;
        ThemeOptions.Children.OfType<RadioButton>().First(c => (string)c.Tag == Services.AppSettings.DefaultTheme).IsChecked = true;
        Preference_Click(sender, e);
    }
}
