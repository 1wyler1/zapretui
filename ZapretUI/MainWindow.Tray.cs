using System.Windows;
using System.Windows.Interop;
using ZapretUI.Services;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace ZapretUI;

public partial class MainWindow
{
    private Forms.NotifyIcon? _tray;
    private Forms.ToolStripMenuItem? _videoItem;
    private WindowState _restoreState = WindowState.Normal;
    private bool _exiting, _restoring;

    internal void RequestExit()
    {
        if (_exiting) return;
        if (_domainsDirty) RestoreFromTray();
        Close();
    }

    internal void StartDesktop(bool background)
    {
        try
        {
            using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico")).Stream;
            using var icon = new Drawing.Icon(stream, 32, 32);
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add(UiText.Get("Открыть ZapretUI"), null, (_, _) => RestoreFromTray());
            _videoItem = new Forms.ToolStripMenuItem(UiText.Get("Локальный прокси YouTube"))
            {
                Checked = _settings.YouTubeRelayEnabled,
                ToolTipText = UiText.Get("При активной стратегии попробует сменить видеосервер при задержке. По умолчанию выключен.")
            };
            _videoItem.Click += (_, _) => ToggleVideoRelay();
            menu.Items.Add(_videoItem);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(UiText.Get("Выйти из ZapretUI"), null, (_, _) => RequestExit());
            _tray = new Forms.NotifyIcon
            {
                Icon = (Drawing.Icon)icon.Clone(),
                Text = "ZapretUI",
                ContextMenuStrip = menu
            };
            _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) RestoreFromTray(); };
            _tray.Visible = true;
        }
        catch (Exception ex)
        {
            DisposeTray();
            AppendLog(UiText.Get("[Трей] Не удалось создать значок. ") + ex.Message);
        }
        try { LoginPref.IsChecked = LoginTask.IsEnabled(); }
        catch (Exception ex) { AppendLog(UiText.Get("[Автозапуск] ") + ex.Message); }
        RefreshTray();
        if (!background || _tray == null) Show();
        InitReleases();
        Dispatcher.InvokeAsync(StartAiAutomation);
        if (!background) return;

        Intro.Visibility = Visibility.Collapsed;
        // A hidden startup must still receive Windows session and shutdown messages.
        new WindowInteropHelper(this).EnsureHandle();
        if (StrategyList.SelectedItem is not StrategyItem selected || selected.Name != _settings.LastStrategyName)
        {
            StartupWarning(UiText.Get("Сохранённая стратегия не найдена. Выберите стратегию в ZapretUI."));
            return;
        }
        StartSelectedStrategy();
        if (!_runner.IsRunning) StartupWarning(UiText.Get("Не удалось запустить стратегию. Откройте журнал ZapretUI."));
        RefreshTray();
    }

    private void StartupWarning(string message)
    {
        AppendLog(UiText.Get("[Автозапуск] ") + message);
        if (_settings.BackgroundAlerts) _tray?.ShowBalloonTip(5000, "ZapretUI", message, Forms.ToolTipIcon.Warning);
    }

    private void HandleTrayWindowState()
    {
        if (WindowState != WindowState.Minimized) _restoreState = WindowState;
        else if (_tray != null && !_restoring && _settings.MinimizeToTray) Hide();
    }

    internal void RestoreFromTray()
    {
        if (_exiting || _restoring) return;
        _restoring = true;
        try
        {
            // Apply the native restore after Show, otherwise WPF can retain a minimized HWND.
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = _restoreState;
            Activate();
        }
        finally { _restoring = false; }
    }

    private void RefreshTray()
    {
        LoginPref.IsEnabled = !_isBenchmarking;
        VideoRelayPref.IsChecked = _settings.YouTubeRelayEnabled;
        VideoRelayPref.IsEnabled = !_isBenchmarking;
        if (_tray == null) return;
        string status = _isBenchmarking ? UiText.Get("ZapretUI · Проверка стратегий") :
            _runner.IsRunning ? UiText.Format($"ZapretUI · Подключено · {_activeStrategy?.ShortCode}") : UiText.Get("ZapretUI · Отключено");
        _tray.Text = status.Length > 120 ? status[..120] : status;
        if (_videoItem != null)
        {
            _videoItem.Checked = _settings.YouTubeRelayEnabled;
            _videoItem.Enabled = !_isBenchmarking;
        }
    }

    private void ToggleVideoRelay()
    {
        if (_exiting || _isBenchmarking) return;
        bool old = _settings.YouTubeRelayEnabled;
        _settings.YouTubeRelayEnabled = !old;
        if (!SaveCurrentSettings())
        {
            _settings.YouTubeRelayEnabled = old;
            SaveHint.Text = UiText.Get("Не удалось сохранить");
            SaveHint.Foreground = Amber;
            _tray?.ShowBalloonTip(4000, "ZapretUI", UiText.Get("Не удалось сохранить настройку YouTube."), Forms.ToolTipIcon.Warning);
        }
        else
        {
            SaveHint.Text = UiText.Get("Изменения сохранены");
            SaveHint.Foreground = Accent;
            bool running = _runner.IsRunning;
            if (!SyncVideo(running))
            {
                _settings.YouTubeRelayEnabled = old;
                SaveHint.Text = SaveCurrentSettings()
                    ? VpnText("Прокси YouTube не изменён. Проверьте журнал.", "YouTube proxy unchanged. Check the log.")
                    : UiText.Get("Не удалось сохранить");
                SaveHint.Foreground = Amber;
                _tray?.ShowBalloonTip(4000, "ZapretUI", SaveHint.Text, Forms.ToolTipIcon.Warning);
            }
            else if (running && _settings.YouTubeRelayEnabled && _video == null)
                _tray?.ShowBalloonTip(4000, "ZapretUI", VpnText(
                    "Прокси YouTube не запущен. Видеосерверы исключены в «Доменах».",
                    "YouTube proxy did not start. Video servers are excluded in Domains."), Forms.ToolTipIcon.Info);
            else if (!running)
                AppendLog(UiText.Get("[YT] Настройка YouTube сохранена до следующего запуска стратегии."));
        }
        RefreshTray();
    }


    private void ChangeLogin(bool enable)
    {
        try
        {
            if (enable && (StrategyList.SelectedItem == null || !SaveCurrentSettings()))
                throw new InvalidOperationException(UiText.Get("Сначала выберите и сохраните стратегию."));
            LoginTask.SetEnabled(enable);
            LoginPref.IsChecked = enable;
            AppendLog(enable ? UiText.Get("[Автозапуск] При входе в Windows выбранная стратегия запустится в трее.")
                             : UiText.Get("[Автозапуск] Отключён."));
        }
        catch (Exception ex)
        {
            LoginPref.IsChecked = !enable;
            RestoreFromTray();
            AppendLog(UiText.Get("[Автозапуск] ") + ex.Message);
            MessageBox.Show(this, UiText.Get("Не удалось изменить автозапуск. ") + ex.Message,
                "ZapretUI", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        RefreshTray();
    }

    private void DisposeTray()
    {
        if (_tray == null) return;
        _tray.Visible = false;
        _tray.ContextMenuStrip?.Dispose();
        _tray.Icon?.Dispose();
        _tray.Dispose();
        _tray = null;
        _videoItem = null;
    }
}
