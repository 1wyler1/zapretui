using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ZapretUI.Services;

namespace ZapretUI;

public partial class MainWindow : Window
{
    // Inno Setup checks this handle before updating or removing files.
    private readonly Mutex _appLifetime = new(false, @"Local\ZapretUI.8F4E2C91.Running");
    private readonly ZapretRunner _runner = new();
    private readonly TelegramWsProxy _tgProxy = new();
    private readonly StrategyTester _tester = new();
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _uptimeTimer;

    private List<StrategyItem> _strategies = [];
    private StrategyItem? _activeStrategy;
    private StrategyItem? _adaptiveFallback;
    private CancellationTokenSource? _benchmarkCts;
    private long _sessionStartedAt;
    private bool _isLoaded;
    private bool _isBenchmarking;
    private bool _wasActive;

    private enum RightTab { Home, Strategies, Domains, Log, Ai, Settings, Statistics }
    private bool _domainsDirty;
    private bool _suppressDomainsDirty;

    // Палитра швейцарской сетки
    private static readonly SolidColorBrush BgObsidian = new(Color.FromRgb(10, 12, 14));
    private static readonly SolidColorBrush BorderSubtle = new(Color.FromRgb(38, 44, 51));
    private static readonly SolidColorBrush StarkWhite = new(Color.FromRgb(244, 246, 248));
    private static readonly SolidColorBrush PureWhite = new(Color.FromRgb(255, 255, 255));
    private static readonly SolidColorBrush MutedGray = new(Color.FromRgb(148, 165, 180));
    private static readonly SolidColorBrush TelemetryGray = new(Color.FromRgb(154, 172, 188));
    private static readonly SolidColorBrush Amber = new(Color.FromRgb(245, 158, 11));
    private static readonly SolidColorBrush Red = new(Color.FromRgb(244, 63, 94));

    private void StartIntro(object? sender, EventArgs e)
    {
        ContentRendered -= StartIntro;
        if (Intro.Visibility != Visibility.Visible) return;

        static DoubleAnimation Motion(double from, double to, int start, int length) =>
            new(from, to, TimeSpan.FromMilliseconds(length))
            {
                BeginTime = TimeSpan.FromMilliseconds(start),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };

        // Keep the name centered until the version starts to appear.
        IntroOffset.X = IntroVersionSlot.ActualWidth / 2;
        IntroName.BeginAnimation(OpacityProperty, Motion(0, 1, 0, 320));
        IntroOffset.BeginAnimation(TranslateTransform.YProperty, Motion(12, 0, 0, 360));
        IntroOffset.BeginAnimation(TranslateTransform.XProperty, Motion(IntroOffset.X, 0, 430, 410));
        VersionOffset.BeginAnimation(TranslateTransform.YProperty, Motion(18, 0, 580, 330));
        IntroVersion.BeginAnimation(OpacityProperty, Motion(0, 1, 580, 310));

        var fade = Motion(1, 0, 1210, 340);
        fade.EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut };
        fade.Completed += (_, _) => Intro.Visibility = Visibility.Collapsed;
        Intro.BeginAnimation(OpacityProperty, fade);
    }

    private void SkipIntro(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        Intro.Visibility = Visibility.Collapsed;
    }

    public MainWindow(AppSettings settings)
    {
        InitializeComponent();
        BrandVersion.Text = IntroVersion.Text = GitHubUpdates.Label(GitHubUpdates.Current);
        CurrentBuild.Text = "ZapretUI " + BrandVersion.Text;

        ContentRendered += StartIntro;

        _settings = settings;
        _customSites=VpnSites.Selected(_settings);
        _settings.VpnApplications=VpnTunnel.LoadApps(_settings.VpnApplications);
        VpnSiteInput.TextChanged += (_, _) => ShowVpnSiteHint();
        RefreshVpnSiteAction();
        string[] art = ["gemini-color", "openai", "claude-color", "aistudio"];
        for (int i = 0; i < AiServices.Sites.Length; i++)
        {
            var site = AiServices.Sites[i];
            var tile = new CheckBox { Content = site.Name, Tag = site, IsChecked = _settings.AiSelectedSites?.Contains(site.Name) ?? (i == 0),
                DataContext = new System.Windows.Media.Imaging.BitmapImage(new Uri(
                    $"pack://application:,,,/Assets/ai/{art[i]}.png")),
                ToolTip = string.Join("\n", site.Domains) };
            tile.Checked += (_, _) => UpdateSiteCount();
            tile.Unchecked += (_, _) => UpdateSiteCount();
            SitesGrid.Children.Add(tile);
        }
        UpdateSiteCount();

        StateChanged += (_, _) =>
        {
            HandleTrayWindowState();
            SignalWave.UpdateClock();
            AiWave.UpdateClock();
            PanelWave.UpdateClock();
            RootBorder.Margin = WindowState == WindowState.Maximized
                ? new Thickness(7)
                : new Thickness(0);
        };

        InitializePreferences();
        GameFilterCheck.IsChecked = _settings.GameFilterEnabled;

        _uptimeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _uptimeTimer.Tick += (_, _) => UpdateHeroTelemetry();

        _runner.LogReceived += OnLogReceived;
        _runner.StateChanged += OnStateChanged;
        _tgProxy.LogReceived += OnLogReceived;

        if (_settings.TelegramBypassEnabled)
            _tgProxy.Start();

        LoadStrategies();
        try { _runner.EnsureUserLists(); }
        catch (Exception ex) { AppendLog(ex.Message); }
        LoadUserDomains();
        UpdatePowerVisuals(_runner.IsRunning);
        _isLoaded = true;
        PresentTab(RightTab.Home);
        IsVisibleChanged += WindowVisibilityChanged;
        StartStatistics();
        if (AcquireAi())
        {
            try
            {
                try { BrokerClient.ClearDesktop(); }
                finally { RecoverAiRoute(); }
            }
            catch (AiServices.ConfigError ex) { AiMessage(ex.Message, true); }
            catch { AiMessage(UiText.Get("Проверьте hosts и параметры прокси Windows."), true); }
            finally { ReleaseAi(); }
        }
    }

    private void LoadStrategies()
    {
        _strategies = StrategyStore.Load();
        if (StrategyStore.Restore(_settings.Adaptive, _strategies) is { } savedAdaptive)
        {
            _strategies.Insert(0, savedAdaptive);
            AdaptiveSetup.Visibility = Visibility.Collapsed;
        }
        StrategyList.ItemsSource = _strategies;

        if (_strategies.Count == 0) return;

        _settings.LastStrategyName = StrategyStore.UpgradeName(_settings.LastStrategyName);

        var saved = _strategies.FirstOrDefault(s => s.Name == _settings.LastStrategyName);
        var replacement = _settings.LastStrategyName?.Split('·')[0].Trim() switch
        {
            "A2" => "A1",
            "V7" => "L2",
            "L1" => "V5",
            "M3" => "M1",
            _ => null
        };
        var initial = saved ?? _strategies.FirstOrDefault(s => s.ShortCode == replacement) ?? _strategies.First(s => !s.IsPersonal);
        if (saved == null && replacement != null)
            AppendLog(UiText.Format($"[{DateTime.Now:HH:mm:ss}] [ИНФО] Вместо {_settings.LastStrategyName} выбрана {initial.ShortCode}."));

        StrategyList.SelectedItem = initial;
        StrategyList.ScrollIntoView(initial);
        UpdateHeroTelemetry();
        AppendLog(UiText.Format($"[{DateTime.Now:HH:mm:ss}] [ИНФО] Загружено стратегий: {_strategies.Count}. Выбрана: {initial.LogName}"));
    }

    private bool SaveCurrentSettings()
    {
        if (!_isLoaded) return false;

        _settings.LastStrategyName = (StrategyList.SelectedItem as StrategyItem)?.Name;
        _settings.GameFilterEnabled = GameFilterCheck.IsChecked == true;
        if (_settings.Save()) return true;
        AppendLog(UiText.Get("[Настройки] Не удалось сохранить настройки. Проверьте права доступа."));
        return false;
    }

    // Управление окном
    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_tray != null && _settings.MinimizeToTray) Hide();
        else WindowState = WindowState.Minimized;
    }
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    // Переключение вкладок
    private void TabHomeButton_Click(object sender, RoutedEventArgs e) => SwitchTab(RightTab.Home);
    private void QuickPower_Click(object sender, RoutedEventArgs e)
    {
        if (GuideLayer.Visibility == Visibility.Visible) return;
        if (_isBenchmarking) _benchmarkCts?.Cancel();
        else ToggleButton_Click(sender, e);
    }

    private void TabStrategiesButton_Click(object sender, RoutedEventArgs e) => SwitchTab(RightTab.Strategies);
    private void TabDomainsButton_Click(object sender, RoutedEventArgs e) => SwitchTab(RightTab.Domains);
    private void TabLogButton_Click(object sender, RoutedEventArgs e) => SwitchTab(RightTab.Log);
    private void FooterLogTicker_Click(object sender, MouseButtonEventArgs e) => SwitchTab(RightTab.Log);

    private RightTab _currentTab = RightTab.Home;

    private void SwitchTab(RightTab tab)
    {
        if (GuideLayer.Visibility == Visibility.Visible)
        {
            StartChapter(tab switch { RightTab.Domains => 2, RightTab.Log => 4, RightTab.Ai => 1, RightTab.Settings => 5, RightTab.Statistics => 7, _ => 0 });
            return;
        }
        if (AiPanel.IsVisible && VpnSitesPage.IsVisible && !CanLeaveVpnGroups()) return;
        if (AiPanel.IsVisible && VpnAppsPage.IsVisible && !CanLeaveVpnApps()) return;
        if (tab == RightTab.Ai) EnsureServersLoaded();
        if (tab == RightTab.Strategies && _isLoaded && !_isBenchmarking) RefreshDnsStatus();
        bool changed = tab != _currentTab;
        _currentTab = tab;
        if (tab != RightTab.Ai) { VpnKey.Clear(); _pingTask?.Cancel(); _speedTask?.Cancel(); _subscriptionTask?.Cancel(); }
        PresentTab(tab);
        if (changed && _settings.AnimateWaves && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast)
        {
            var slide = new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(210))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
            PageOffset.BeginAnimation(TranslateTransform.YProperty, slide);
            WorkArea.BeginAnimation(OpacityProperty, new DoubleAnimation(.55, 1, TimeSpan.FromMilliseconds(180)) { FillBehavior = FillBehavior.Stop });
        }
        if (AiNotice.Visibility == Visibility.Visible) AiNoticeOk.Focus();
        else if (tab == RightTab.Ai) ShowAiPage(AiHome);
        if (tab == RightTab.Domains && !_domainsDirty) LoadUserDomains();
        if (tab == RightTab.Log) LogBox.ScrollToEnd();
    }

    private void PresentTab(RightTab tab, bool preview = false)
    {
        bool showNotice = tab == RightTab.Ai && !_settings.AiNoticeAccepted && !preview;
        AiNotice.Visibility = showNotice ? Visibility.Visible : Visibility.Collapsed;
        AiPanel.Visibility = tab == RightTab.Ai && !showNotice ? Visibility.Visible : Visibility.Collapsed;
        StrategiesPanel.Visibility = tab == RightTab.Strategies ? Visibility.Visible : Visibility.Collapsed;
        DomainsPanel.Visibility = tab == RightTab.Domains ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanel.Visibility = tab == RightTab.Settings ? Visibility.Visible : Visibility.Collapsed;
        if (tab != RightTab.Settings) _healthTask?.Cancel();
        else if (HealthChoice.IsChecked == true && !preview) RefreshHealth(false);
        StatsPanel.Visibility = tab == RightTab.Statistics ? Visibility.Visible : Visibility.Collapsed;
        if (tab == RightTab.Statistics) RenderStatistics();
        else AdapterPopup.IsOpen = false;
        LogPanel.Visibility = tab == RightTab.Log ? Visibility.Visible : Visibility.Collapsed;
        HomePanel.Visibility = tab == RightTab.Home ? Visibility.Visible : Visibility.Collapsed;
        DomainsToolbar.Visibility = DomainsPanel.Visibility;
        LogToolbar.Visibility = LogPanel.Visibility;
        if (tab == RightTab.Log) FlushLog();
        QuickPower.Visibility = tab == RightTab.Home || preview ? Visibility.Collapsed : Visibility.Visible;
        PageTitle.Text = tab switch
        {
            RightTab.Home => UiText.Get("Главная"), RightTab.Strategies => UiText.Get("Стратегии"), RightTab.Ai => "VPN",
            RightTab.Domains => UiText.Get("Домены"), RightTab.Log => UiText.Get("Журнал"), RightTab.Statistics => UiText.Get("Статистика"), _ => UiText.Get("Настройки")
        };
        void Highlight(Button button, RightTab target)
        {
            button.Foreground = tab == target ? Accent : TelemetryGray;
            button.BorderBrush = tab == target ? Accent : Brushes.Transparent;
        }
        Highlight(TabHomeButton, RightTab.Home);
        Highlight(TabStrategiesButton, RightTab.Strategies);
        Highlight(TabDomainsButton, RightTab.Domains);
        Highlight(TabSettingsButton, RightTab.Settings);
        Highlight(TabStats, RightTab.Statistics);
        Highlight(TabLogButton, RightTab.Log);
        Highlight(GeminiButton, RightTab.Ai);
    }

    // Strategy and VPN commands share one serialized service pipe. Queue a
    // power click rather than taking its lock while the VPN is changing routes.
    private bool? _queuedPower;
    private bool VpnChangingRoutes => _vpnCleanup != null || _aiTask != null && !_vpnTesting;
    private bool NetworkCheckBusy => _isBenchmarking || _dnsBusy;

    // Direct requests bypass PAC, but still follow the system routes installed by a full VPN.
    private string? VpnCheckNotice => VpnChangingRoutes || ServerSwitchBusy || ServerSpeedBusy
        ? VpnText("Дождитесь окончания подключения или проверки скорости VPN и повторите проверку.",
                  "Wait for the VPN connection or speed test to finish, then try again.")
        : _tunnel?.UsesAdapter == true
            ? VpnText("Полный VPN направляет запросы через свой сервер. Для проверки своей сети выберите «Выборочно» или отключите VPN.",
                      "Full VPN routes requests through its server. To test your own network, switch to Selective mode or disconnect the VPN.")
            : null;

    private static string VpnStartBlockedNotice => VpnText(
        "Дождитесь окончания проверки стратегий или DNS и подключите VPN снова.",
        "Wait for the strategy or DNS test to finish, then connect the VPN again.");

    private bool CanStartNetworkCheck()
    {
        if (VpnCheckNotice is not { } notice) return true;
        MessageBox.Show(this, notice, "ZapretUI", MessageBoxButton.OK, MessageBoxImage.Information);
        return false;
    }

    private void RunQueuedPower()
    {
        if (VpnChangingRoutes || _queuedPower is not bool start) return;
        _queuedPower = null;
        if (_exiting || _isBenchmarking) return;
        if (start) StartSelectedStrategy();
        else if (_runner.IsRunning) _runner.Stop();
    }

    private void ToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBenchmarking) return;
        if (VpnChangingRoutes)
        {
            _queuedPower = !_runner.IsRunning;
            return;
        }
        _queuedPower = null;

        if (_runner.IsRunning)
        {
            _runner.Stop();
            return;
        }

        StartSelectedStrategy();
    }

    private async void BenchmarkButton_Click(object sender, RoutedEventArgs e)
    {
        if (_dnsBusy) return;
        if (_isBenchmarking)
        {
            _benchmarkCts?.Cancel();
            return;
        }

        SwitchTab(RightTab.Strategies);
        bool preferAdaptive = sender == AdaptiveSetup || sender is Button { DataContext: StrategyItem { IsPersonal: true } };
        await RunBenchmarkAsync(preferAdaptive);
    }

    private void ShowStrategySummary()
    {
        StrategyCaption.Text = (StrategyList.SelectedItem as StrategyItem)?.Summary
            ?? UiText.Get("Выберите стратегию или запустите проверку.");
    }

    private async Task RunBenchmarkAsync(bool preferAdaptive)
    {
        if (_exiting || NetworkCheckBusy || !CanStartNetworkCheck()) return;
        var previousSelection = StrategyList.SelectedItem;
        var previousActive = _runner.IsRunning ? _activeStrategy : null;
        bool committed = false;
        var videoSample = _video?.RecentStall();
        _isBenchmarking = true;
        SyncVideo(false);
        _benchmarkCts = new CancellationTokenSource();
        var ct = _benchmarkCts.Token;

        SetBenchmarkUiState(true);
        _uptimeTimer.Stop();
        _wasActive = false;
        _activeStrategy = null;

        foreach (var s in _strategies)
        {
            s.IsActive = false;
            s.ResetTestState();
        }

        bool gameFilter = GameFilterCheck.IsChecked == true;
        bool tgBypass = _tgProxy.IsRunning;
        var results = new List<StrategyTestResult>();
        DnsAdvice? dnsSummary = null;
        var standard = _strategies.Where(s => !s.IsPersonal).ToArray();
        StrategyTestResult? verified = null;
        _adaptiveFallback = null;
        string? fallbackNotice = null;
        if (preferAdaptive)
            AppendLog(UiText.Get("[Adaptive] Сначала проверяю стратегии по отдельности, затем соберу и проверю профиль A1."));

        AppendLog(UiText.Format($"[{DateTime.Now:HH:mm:ss}] [ТЕСТ] Старт автоподбора по {standard.Length} стратегиям. Проверяем YouTube, превью YT, Discord, файлы Discord и X."));

        try
        {
            // WaitForExit may take up to two seconds. Never block WPF between probes.
            await Task.Run(_runner.Stop);
            ct.ThrowIfCancellationRequested();
            var warmup = _tester.WarmUpDnsAsync(AppendLog, ct);
            var recent = StrategyTester.ValidateVideoAsync(videoSample, ct);
            await Task.WhenAll(warmup, recent);
            var videoEndpoint = await recent;
            if (videoEndpoint != null)
                AppendLog(VpnText("[ТЕСТ] После повторных задержек дополнительно проверю TLS на недавнем видеосервере YouTube.",
                    "[TEST] After repeated stalls, also checking TLS on a recent YouTube video server."));

            for (int i = 0; i < standard.Length; i++)
            {
                ct.ThrowIfCancellationRequested();

                var strategy = standard[i];
                StrategyCaption.Text = HeroTelemetryText.Text = (preferAdaptive ? "Adaptive · " : "") +
                    UiText.Format($"ТЕСТ {i + 1}/{standard.Length} · {strategy.ShortCode}");
                strategy.BadgeText = UiText.Get("Проверка…");
                strategy.BadgeBrush = Amber;
                StrategyList.SelectedItem = strategy;
                StrategyList.ScrollIntoView(strategy);

                var res = await _tester.TestStrategyAsync(_runner, strategy, gameFilter, tgBypass, ct, videoEndpoint);
                results.Add(res);
                await Task.Run(_runner.Stop);
                ct.ThrowIfCancellationRequested();

                ApplyResultToStrategy(res);
                AppendLog(UiText.Format($"[{DateTime.Now:HH:mm:ss}] [ТЕСТ] {strategy.LogName} -> {strategy.ScoreHint ?? strategy.ScoreText} {(res.PassedCount > 0 ? $"({res.AvgLatencyMs} ms)" : "")}"));
            }

            ct.ThrowIfCancellationRequested();
            dnsSummary = DnsAdvice.Evaluate(results, _tester.UsedBackupDns, _tester.SyntheticDns);
            var selection = await AdaptiveSelection.VerifyAsync(results, preferAdaptive, async (candidate, retry, token) =>
            {
                StrategyCaption.Text = retry
                    ? UiText.Get("Adaptive · Повторно проверяем все пять сервисов")
                    : UiText.Get("Adaptive · Проверяем сочетание правил для вашей сети");
                HeroTelemetryText.Text = UiText.Get("Проверка Adaptive");
                try { return await _tester.TestStrategyAsync(_runner, candidate, gameFilter, tgBypass, token, videoEndpoint); }
                finally { await Task.Run(_runner.Stop); }
            }, AppendLog, ct);
            verified = selection.Verified;
            string adaptiveFailure = selection.Reason;
            if (verified != null) results.Add(verified);

            while (StrategyTester.PickBest(results) is { } fastest)
            {
                var best = preferAdaptive && verified != null ? verified : fastest;
                ct.ThrowIfCancellationRequested();
                if (await _runner.StartForTestAsync(best.Strategy, gameFilter, tgBypass, ct))
                {
                    ct.ThrowIfCancellationRequested();
                    if (_runner.IsRunning)
                    {
                        // Commit only after the winning engine has started. Cancellation keeps the old plan.
                        foreach (var old in _strategies.Where(s => s.IsPersonal)) _lastTests.Remove(old);
                        _strategies.RemoveAll(s => s.IsPersonal);
                        if (verified != null)
                        {
                            ApplyResultToStrategy(verified);
                            _strategies.Insert(0, verified.Strategy);
                        }
                        _settings.Adaptive = verified?.Strategy.Plan;
                        StrategyList.Items.Refresh();
                        _activeStrategy = best.Strategy;
                        if (!preferAdaptive)
                        {
                            fastest.Strategy.BadgeText = UiText.Get("Лучшая");
                            fastest.Strategy.BadgeBrush = Accent;
                        }
                        else if (verified == null)
                        {
                            _adaptiveFallback = best.Strategy;
                            best.Strategy.BadgeText = UiText.Get("Резерв");
                            best.Strategy.BadgeBrush = Amber;
                            fallbackNotice = AdaptiveSelection.FallbackText(best.Strategy, adaptiveFailure);
                            AppendLog("[Adaptive] " + fallbackNotice);
                        }
                        StrategyList.SelectedItem = best.Strategy;
                        StrategyList.ScrollIntoView(best.Strategy);
                        committed = true;
                        SaveCurrentSettings();
                        BenchmarkValueText.Text = $"{best.PassedCount}/{best.TotalCount}";
                        BenchmarkValueText.Foreground = best.StableCount == best.TotalCount ? Accent : Amber;
                        AppendLog(UiText.Format($"[{DateTime.Now:HH:mm:ss}] [ИТОГ] {best.Strategy.LogName} · доступно {best.PassedCount}/{best.TotalCount}, стабильно {best.StableCount}/{best.TotalCount}, {best.AvgLatencyMs} мс."));
                        return;
                    }
                }

                AppendLog(UiText.Format($"[ТЕСТ] Не удалось запустить {best.Strategy.ShortCode}. Проверяю следующий вариант."));
                if (best.Strategy.IsPersonal)
                {
                    verified = null;
                    adaptiveFailure = UiText.Get("Профиль A1 прошёл проверку, но не запустился.");
                }
                else ApplyResultToStrategy(best with { EngineCrashed = true, ErrorReason = _runner.LastError });
                results.Remove(best);
                await Task.Run(_runner.Stop);
            }

            ct.ThrowIfCancellationRequested();
            BenchmarkValueText.Text = UiText.Get("Старт");
            BenchmarkValueText.Foreground = Red;
            AppendLog(UiText.Get("[ИТОГ] Подходящая стратегия не найдена. Одних изображений недостаточно для подключения."));
        }
        catch (OperationCanceledException)
        {
            await Task.Run(_runner.Stop);
            BenchmarkValueText.Text = UiText.Get("Старт");
            BenchmarkValueText.Foreground = StarkWhite;
            AppendLog(UiText.Format($"[{DateTime.Now:HH:mm:ss}] [ТЕСТ] Проверка прервана пользователем."));
        }
        catch (Exception ex)
        {
            await Task.Run(_runner.Stop);
            BenchmarkValueText.Text = UiText.Get("Старт");
            BenchmarkValueText.Foreground = StarkWhite;
            AppendLog(UiText.Get("[ТЕСТ] Проверка остановлена. ") + ex.Message);
        }
        finally
        {
            foreach (var item in _strategies)
                if (item.BadgeText == UiText.Get("Проверка…")) item.BadgeText = "";
            if (!committed && previousSelection != null)
            {
                StrategyList.SelectedItem = previousSelection;
                StrategyList.ScrollIntoView(previousSelection);
            }
            // The Stop button cancels the comparison, not the pre-existing connection.
            if (!committed && !_exiting && previousActive != null && !_runner.IsRunning)
            {
                if (await Task.Run(() => _runner.Start(previousActive, gameFilter, tgBypass)))
                {
                    _activeStrategy = previousActive;
                    AppendLog(UiText.Format($"[ТЕСТ] Возвращаю стратегию {previousActive.ShortCode}."));
                }
                else AppendLog(UiText.Get("[ТЕСТ] Не удалось вернуть прежнюю стратегию."));
            }
            _isBenchmarking = false;
            if (!_exiting) SyncVideo(_runner.IsRunning);
            _benchmarkCts?.Dispose();
            _benchmarkCts = null;
            SetBenchmarkUiState(false);
            if (!_exiting && !ct.IsCancellationRequested && dnsSummary != null)
                ShowDnsAdvice(dnsSummary);
            if (committed && fallbackNotice != null)
                StrategyCaption.Text = fallbackNotice;
            UpdatePowerVisuals(_runner.IsRunning);
        }
    }

    private void ApplyResultToStrategy(StrategyTestResult res)
    {
        var s = res.Strategy;
        _lastTests[s] = (DateTime.Now,res);
        s.Diagnostic = res.Diagnostic;
        s.Services = [];
        s.TestError = "";
        s.PassedCount = res.PassedCount;
        s.TotalCount = res.TotalCount;
        s.AvgLatencyMs = res.AvgLatencyMs;

        if (res.EngineCrashed)
        {
            s.ScoreText = "ERR";
            s.ScoreBrush = Red;
            s.PassedCount = 0;
            s.AvgLatencyMs = int.MaxValue;
            s.LatencyText = "—";
            s.TestError = string.IsNullOrWhiteSpace(res.ErrorReason)
                ? UiText.Get("Движок не запустился (смотрите журнал)")
                : res.ErrorReason;
            s.BadgeText = UiText.Get("Ошибка");
            s.BadgeBrush = Red;
            return;
        }

        s.BadgeText = "";
        s.ScoreText = $"{res.PassedCount}/{res.TotalCount}";
        s.LatencyText = res.PassedCount > 0 ? UiText.Format($"{res.AvgLatencyMs} мс") : "—";
        s.Services = res.Probes.Select(probe =>
        {
            var status = ServiceStatus.FromProbe(probe);
            if (s.Plan is not { } plan) return status;
            string source = probe.ShortName switch
            {
                "YT" => plan.Youtube, "YT-Img" => plan.Preview, "Discord" => plan.Discord,
                "DC-CDN" => plan.Cdn ?? plan.Base, _ => plan.X
            };
            return status with { Source = source, Hint = $"{status.Hint} · {source}" };
        }).ToArray();

        if (res.StableCount == res.TotalCount)
            s.ScoreBrush = Accent;
        else if (res.PassedCount >= 3)
            s.ScoreBrush = Amber;
        else
            s.ScoreBrush = Red;
    }

    private void SetBenchmarkUiState(bool testing)
    {
        if (!_exiting) UpdateAi();
        DnsMenu.IsEnabled = !testing;
        if (testing)
        {
            _dnsRevision++;
            ClearDnsResults();
            DnsPicker.Visibility = Visibility.Collapsed;
            StrategyContent.Visibility = Visibility.Visible;
            DnsCard.Visibility = Visibility.Collapsed;
            _dnsAdvice = null;
        }
        HomeTestHint.Text = testing ? UiText.Get("Остановить проверку") : BenchmarkValueText.Text.Contains('/')
            ? UiText.Get("Проверка  ·  ") + BenchmarkValueText.Text : UiText.Get("Подобрать лучшую");
        bool hasProfile = _strategies.Any(s => s.ShortCode == "A1");
        AdaptiveSetup.Visibility = hasProfile ? Visibility.Collapsed : Visibility.Visible;
        AdaptiveSetup.IsEnabled = !testing;
        AdaptiveAction.Text = testing ? UiText.Get("Идёт подбор…") : UiText.Get("Подобрать и включить  →");
        if (testing) StrategyCaption.Text = UiText.Get("Подготовка к тесту…");
        else ShowStrategySummary();
        RefreshTray();
        GameFilterCheck.IsEnabled = !testing;
        ConnectTelegramButton.IsEnabled = !testing;
        StrategyList.IsHitTestVisible = !testing;
        StrategyList.Focusable = !testing;

        if (testing)
        {
            SetConnectionWave(ConnectionWave.Mode.Testing);
            HeroTelemetryText.Text = UiText.Get("Подготовка к тесту…");
            HeroTagText.Text = UiText.Get("ПРОВЕРКА");
            HeroTagText.Foreground = Amber;
            HeroStatusText.Text = UiText.Get("Подбор");
            HeroStatusText.Foreground = StarkWhite;
            HeroTelemetryText.Foreground = TelemetryGray;

            PowerLabel.Text = UiText.Get("Остановить тест");
            ToggleButton.Background = Amber;
            ToggleButton.Foreground = BgObsidian;

            BenchmarkValueText.Text = UiText.Get("Стоп");
            BenchmarkValueText.Foreground = Amber;
        }
        else if (BenchmarkValueText.Text == UiText.Get("Стоп"))
        {
            BenchmarkValueText.Text = UiText.Get("Старт");
            BenchmarkValueText.Foreground = StarkWhite;
        }
    }

    private void StartSelectedStrategy()
    {
        if (VpnChangingRoutes) { _queuedPower ??= true; return; }
        _queuedPower = null;
        if (StrategyList.SelectedItem is not StrategyItem selected)
        {
            AppendLog(UiText.Format($"[{DateTime.Now:HH:mm:ss}] [ОШИБКА] Не выбрана стратегия."));
            return;
        }

        _activeStrategy = selected;
        bool gameFilter = GameFilterCheck.IsChecked == true;
        bool tgBypass = _tgProxy.IsRunning;
        if (!_runner.Start(selected, gameFilter, tgBypass))
            UpdatePowerVisuals(false);
        else
            _video?.ResetSession();
    }

    private void StrategyList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isBenchmarking)
        {
            ShowStrategySummary();
            if (StrategyList.SelectedItem is StrategyItem { IsPersonal: true })
                foreach (var item in _strategies.Where(s => s.BadgeText == UiText.Get("Лучшая"))) item.BadgeText = "";
        }
        if (_isLoaded && !_isBenchmarking)
        {
            SaveCurrentSettings();

            if (_runner.IsRunning)
            {
                AppendLog(UiText.Format($"[{DateTime.Now:HH:mm:ss}] [ИНФО] Переключение стратегии..."));
                StartSelectedStrategy();
            }
            else
            {
                UpdateHeroTelemetry();
            }
        }
        else
        {
            UpdateHeroTelemetry();
        }
    }

    private void GameFilterCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isLoaded || _isBenchmarking) return;
        SaveCurrentSettings();

        if (_runner.IsRunning)
        {
            AppendLog(UiText.Format($"[{DateTime.Now:HH:mm:ss}] [ИНФО] Применение настройки GameFilter..."));
            StartSelectedStrategy();
        }
    }

    private void ApplyTelegramState(bool enabled)
    {
        _settings.TelegramBypassEnabled = enabled;
        if (!_settings.Save())
            AppendLog(UiText.Get("[TG-WS] Не удалось сохранить состояние моста для следующего запуска."));
        UpdateFooterStatus();
        if (_runner.IsRunning) StartSelectedStrategy();
    }

    private void StopTelegram_Click(object sender, RoutedEventArgs e)
    {
        if (_isBenchmarking || !_tgProxy.IsRunning) return;
        _tgProxy.Stop();
        ApplyTelegramState(false);
        AppendLog(UiText.Get("[TG-WS] Если Telegram использовал этот мост, отключите прокси в Telegram Desktop."));
    }

    private void ConnectTelegramButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBenchmarking) return;
        if (!_tgProxy.IsRunning)
        {
            _tgProxy.Start();
            if (!_tgProxy.IsRunning)
            {
                UpdateFooterStatus();
                AppendLog(UiText.Format($"[TG-WS] Не удалось запустить мост на порту {TelegramWsProxy.DefaultPort}. Настройки Telegram не изменены."));
                return;
            }
            ApplyTelegramState(true);
        }

        try
        {
            DesktopShell.OpenTelegram();
            AppendLog(UiText.Format($"[{DateTime.Now:HH:mm:ss}] [TG-WS] Отправлен запрос настройки прокси в Telegram Desktop."));
        }
        catch (Exception ex)
        {
            AppendLog(UiText.Format($"[{DateTime.Now:HH:mm:ss}] [TG-WS] Не удалось открыть Telegram: {ex.Message}. Укажите вручную SOCKS5 127.0.0.1:{TelegramWsProxy.DefaultPort}."));
        }
    }

    private void CopyLogButton_Click(object sender, RoutedEventArgs e)
    {
        FlushLog();
        if (!string.IsNullOrEmpty(LogBox.Text))
        {
            Clipboard.SetText(LogBox.Text);
            LastLogTicker.Text = UiText.Get("[ЖУРНАЛ] Скопировано в буфер обмена");
        }
    }

    private void ClearLogButton_Click(object sender, RoutedEventArgs e)
    {
        lock (_logLock)
        {
            _pendingLog.Clear();
            _supportEvents.Clear();
            _tgProxy.ClearTimeouts();
        }
        LogBox.Clear();
        _logLength = 0;
        LastLogTicker.Text = UiText.Get("[ЖУРНАЛ] Очищен");
    }

    // --- Редактор пользовательских доменов ---

    private string UserIncludePath => Path.Combine(_runner.UserListsDir, "list-general-user.txt");
    private string UserExcludePath => Path.Combine(_runner.UserListsDir, "list-exclude-user.txt");

    private string? _includeSnapshot, _excludeSnapshot;
    private bool _domainsLoaded;
    private static string ReadDomains(string path) => File.Exists(path) ? Encoding.UTF8.GetString(SafeFiles.Read(path, 2*1024*1024)).TrimStart('\uFEFF') : "";

    private void LoadUserDomains()
    {
        _suppressDomainsDirty = true;
        try
        {
            string include = ReadDomains(UserIncludePath);
            string exclude = ReadDomains(UserExcludePath);
            _includeSnapshot = include;
            _excludeSnapshot = exclude;
            IncludeDomainsBox.Text = include.TrimEnd();
            ExcludeDomainsBox.Text = exclude.TrimEnd();
            _domainsLoaded = true;
            _domainsDirty = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _domainsLoaded = false;
            AppendLog(UiText.Format($"[ДОМЕНЫ] Не удалось загрузить списки: {ex.Message}"));
        }
        finally
        {
            _suppressDomainsDirty = false;
        }
    }

    private void DomainsBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_suppressDomainsDirty)
        {
            _domainsDirty = true;
            DomainResult.Visibility=Visibility.Collapsed;
        }
    }

    private void DomainQuickInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        DomainResult.Visibility=Visibility.Collapsed;
        DomainQuickPlaceholder.Visibility = string.IsNullOrEmpty(DomainQuickInput.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void DomainQuickInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            QuickAddDomain(toExclude: false);
        }
    }

    private void QuickAddInclude_Click(object sender, RoutedEventArgs e) => QuickAddDomain(toExclude: false);
    private void QuickAddExclude_Click(object sender, RoutedEventArgs e) => QuickAddDomain(toExclude: true);

    private void QuickAddDomain(bool toExclude)
    {
        string? domain = NormalizeDomain(DomainQuickInput.Text);
        if (string.IsNullOrEmpty(domain))
        {
            LastLogTicker.Text = UiText.Get("[ДОМЕНЫ] Введите корректный домен (например, rutracker.org)");
            return;
        }

        var box = toExclude ? ExcludeDomainsBox : IncludeDomainsBox;
        // Parse and validate both lists once, before replacing the user's text.
        if (SaveAndApplyDomains(box, domain)) DomainQuickInput.Clear();
    }

    private void SaveDomainsButton_Click(object sender, RoutedEventArgs e) => SaveAndApplyDomains();

    private bool SaveAndApplyDomains(TextBox? target = null, string? domain = null)
    {
        try
        {
            using var domainLease = SafeFiles.Guard(UserIncludePath);
            if (!_domainsLoaded || ReadDomains(UserIncludePath) != _includeSnapshot ||
                ReadDomains(UserExcludePath) != _excludeSnapshot)
                throw new IOException(UiText.Get("Списки недоступны или изменены вне приложения. Сохраните правки отдельно и заново откройте приложение."));

            var includeLines = CleanDomainList(IncludeDomainsBox.Text, validate: true);
            var excludeLines = CleanDomainList(ExcludeDomainsBox.Text, validate: true);
            if (domain != null)
            {
                bool excludeTarget = target == ExcludeDomainsBox;
                var other = excludeTarget ? includeLines : excludeLines;
                if (other.Contains(domain, StringComparer.OrdinalIgnoreCase))
                    throw new IOException(UiText.Get("Этот домен уже в другом списке. Сначала удалите его оттуда."));
                var list = excludeTarget ? excludeLines : includeLines;
                if (!list.Contains(domain, StringComparer.OrdinalIgnoreCase)) list.Add(domain);
            }

            static string Serialize(List<string> lines) => lines.Count == 0 ? "" :
                string.Join(Environment.NewLine, lines) + Environment.NewLine;
            var include = Serialize(includeLines);
            var exclude = Serialize(excludeLines);
            // Preserve a file with unchanged entries even when it uses LF or no trailing newline.
            bool SameEntries(string next, string? old) => next.TrimEnd('\r','\n') ==
                old?.ReplaceLineEndings(Environment.NewLine).TrimEnd('\r','\n');
            bool saveInclude = !SameEntries(include, _includeSnapshot);
            bool saveExclude = !SameEntries(exclude, _excludeSnapshot);
            bool changed = saveInclude || saveExclude;
            if (changed)
            {
                var oldBoth = CleanDomainList(_includeSnapshot!).Intersect(CleanDomainList(_excludeSnapshot!), StringComparer.OrdinalIgnoreCase);
                var conflict = includeLines.Intersect(excludeLines, StringComparer.OrdinalIgnoreCase)
                    .Except(oldBoth, StringComparer.OrdinalIgnoreCase).FirstOrDefault(line => !line.StartsWith('#'));
                if (conflict != null) throw new IOException(UiText.Format($"Домен {conflict} есть в обоих списках. Оставьте его только в одном."));
            }
            if (saveInclude)
            {
                WriteDomainFile(UserIncludePath, include);
                _includeSnapshot = include;
            }
            if (saveExclude)
            {
                WriteDomainFile(UserExcludePath, exclude);
                _excludeSnapshot = exclude;
            }

            _suppressDomainsDirty = true;
            IncludeDomainsBox.Text = string.Join(Environment.NewLine, includeLines);
            ExcludeDomainsBox.Text = string.Join(Environment.NewLine, excludeLines);
            _suppressDomainsDirty = false;
            _domainsDirty = false;

            AppendLog(UiText.Format($"[{DateTime.Now:HH:mm:ss}] [ДОМЕНЫ] Сохранено: в обход — {includeLines.Count}, в исключения — {excludeLines.Count}."));

            if (changed && !_isBenchmarking && _runner.IsRunning)
            {
                AppendLog(UiText.Format($"[{DateTime.Now:HH:mm:ss}] [ДОМЕНЫ] Перезапуск обхода с обновлёнными списками..."));
                StartSelectedStrategy();
            }
            return true;
        }
        catch (Exception ex)
        {
            _suppressDomainsDirty = false;
            AppendLog(UiText.Format($"[{DateTime.Now:HH:mm:ss}] [ОШИБКА] Не удалось сохранить домены: {ex.Message}"));
            return false;
        }
    }

    private static void WriteDomainFile(string path, string text)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var lease = SafeFiles.Guard(path);
            var data = Encoding.UTF8.GetBytes(text);
            if (data.Length > 2*1024*1024) throw new IOException(UiText.English ? "Domain list exceeds 2 MB." : "Список доменов превышает 2 МБ.");
            SafeFiles.Create(temp,data);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    private void OpenListsFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            DesktopShell.OpenLists(_runner.UserListsDir);
        }
        catch (Exception ex)
        {
            AppendLog(UiText.Format($"[{DateTime.Now:HH:mm:ss}] [ОШИБКА] Не удалось открыть папку списков: {ex.Message}"));
        }
    }

    private static List<string> CleanDomainList(string rawText, bool validate = false)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawLine in rawText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = rawLine.Trim();
            if (trimmed.StartsWith('#'))
            {
                result.Add(trimmed);
                continue;
            }

            string? domain = NormalizeDomain(trimmed);
            if (string.IsNullOrEmpty(domain))
            {
                if (validate && trimmed.Length > 0)
                    throw new IOException(UiText.Get("Проверьте строки в списках. Укажите по одному домену на строку."));
                continue;
            }
            if (seen.Add(domain))
                result.Add(domain);
        }

        return result;
    }

    private static string? NormalizeDomain(string? input) => DomainRules.Normalize(input);

    private async void CheckDomain_Click(object sender, RoutedEventArgs e)
    {
        bool en=UiText.English;
        string? host=DomainRules.Normalize(DomainQuickInput.Text,keepWww:true)?.TrimStart('^');
        string input=DomainQuickInput.Text;
        DomainResult.Visibility=Visibility.Visible;
        if(host==null || System.Net.IPAddress.TryParse(host,out _))
        {
            DomainResult.Text=en ? "Enter a domain or a website URL." : "Укажите домен или ссылку на сайт.";
            return;
        }
        if(_domainsDirty || _isBenchmarking)
        {
            DomainResult.Text=en ? "Save changes and wait for the strategy test to finish." :
                "Сохраните изменения и дождитесь окончания проверки стратегий.";
            return;
        }
        CheckDomain.IsEnabled=false;
        try
        {
            var pid=_runner.CurrentPid;
            if (VpnFullMode && _tunnel is { Running:true })
            {
                DomainResult.Text=host+" · "+VpnText("Включён полный VPN. Для проверки прямого подключения отключите VPN.",
                    "Full VPN is on. Disconnect it to test the direct connection.");
                return;
            }
            var vpn=_tunnel is { Running:true } ? _vpnDomains : Array.Empty<string>();
            var match=DomainRules.Match(host,UserIncludePath,UserExcludePath,_runner.ListsDir,vpn);
            if(match.Vpn)
            {
                DomainResult.Text=host+" · "+(en ? "VPN rule active. Direct test skipped." :
                    "Есть правило VPN. Прямое подключение не проверялось.");
                return;
            }
            string prefix=host+" · "+match.Label(en)+" · "+(pid==null ?
                (en ? "Strategy off" : "Стратегия выключена") : HealthCheck.Code(_activeStrategy?.ShortCode));
            DomainResult.Text=prefix+" · DNS…";
            var result=await HealthCheck.ProbeDomain(host,_releaseLifetime.Token);
            if(_exiting || input!=DomainQuickInput.Text) return;
            if(pid!=_runner.CurrentPid || _domainsDirty || _isBenchmarking)
            {
                DomainResult.Text=en ? "Settings changed. Repeat the test." : "Настройки изменились. Повторите проверку.";
                return;
            }
            DomainResult.Text=prefix+"\n"+result.Detail+(result.Level!=HealthLevel.Ok ? "" :
                en ? "\nTLS connected. Page loading was not tested. Compare browser DNS, VPN and extensions." :
                     "\nTLS работает. Страницу не загружали. Сравните DNS, VPN и расширения браузеров.");
        }
        catch(OperationCanceledException) { DomainResult.Visibility=Visibility.Collapsed; }
        catch(Exception) { DomainResult.Text=en ? "Could not check domain rules." : "Не удалось проверить правила домена."; }
        finally { CheckDomain.IsEnabled=true; }
    }

    private void OnLogReceived(string line) => AppendLog(line);
    private void OnStateChanged(bool running) => Dispatcher.InvokeAsync(() =>
    {
        // При перезапуске событие Stop может попасть в UI уже после нового Start.
        if (!_exiting && running == _runner.IsRunning)
        {
            if (!_isBenchmarking) SyncVideo(running);
            if (!running && _wasActive && !IsVisible && !_isBenchmarking)
                StartupWarning(UiText.Get("Стратегия остановлена. Подробности в журнале ZapretUI."));
            _tgProxy.ResetRouteCache();
            UpdatePowerVisuals(running);
        }
    });

    private void SetConnectionWave(ConnectionWave.Mode mode)
    {
        if (SystemParameters.HighContrast) mode = ConnectionWave.Mode.Idle;
        SignalWave.SetMode(mode);
        PanelWave.SetMode(mode);
    }

    private void UpdatePowerVisuals(bool running)
    {
        UpdateFooterStatus();

        if (_isBenchmarking) return;

        RefreshTray();
        if (_adaptiveFallback != null && (!running || _adaptiveFallback != _activeStrategy))
        {
            _adaptiveFallback.BadgeText = "";
            _adaptiveFallback = null;
            ShowStrategySummary();
        }
        SetConnectionWave(running ? ConnectionWave.Mode.Online : ConnectionWave.Mode.Idle);
        foreach (var item in _strategies)
            item.IsActive = running && ReferenceEquals(item, _activeStrategy);

        if (running)
        {
            HeroTagText.Text = "WINWS2";
            HeroTagText.Foreground = Accent;

            HeroStatusText.Text = UiText.Get("Подключено");
            HeroStatusText.Foreground = StarkWhite;
            HeroTelemetryText.Foreground = TelemetryGray;

            PowerLabel.Text = UiText.Get("Отключить");
            ToggleButton.Background = ConnectedFill;
            ToggleButton.Foreground = PureWhite;

            if (!_wasActive)
            {
                _sessionStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                if (IsVisible) _uptimeTimer.Start();
            }

            _wasActive = true;
            UpdateHeroTelemetry();
        }
        else
        {
            _wasActive = false;
            _activeStrategy = null;
            _uptimeTimer.Stop();

            HeroTagText.Text = "WINWS2";
            HeroTagText.Foreground = MutedGray;

            HeroStatusText.Text = UiText.Get("Отключено");
            HeroStatusText.Foreground = StarkWhite;
            HeroTelemetryText.Foreground = TelemetryGray;

            PowerLabel.Text = UiText.Get("Подключить");
            ToggleButton.Background = Accent;
            ToggleButton.Foreground = BgObsidian;

            UpdateHeroTelemetry();
        }
    }

    // Do not touch the text document or run the uptime timer while in the tray.
    private void WindowVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        lock (_logLock) _logVisible = IsVisible;
        if (!IsVisible)
        {
            _uptimeTimer.Stop();
            return;
        }
        FlushLog();
        if (!_wasActive) return;
        UpdateHeroTelemetry();
        _uptimeTimer.Start();
    }

    private void UpdateHeroTelemetry()
    {
        if (_isBenchmarking) return;

        var current = _activeStrategy ?? StrategyList.SelectedItem as StrategyItem;

        if (_wasActive)
        {
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_sessionStartedAt);
            string code = current?.ShortCode ?? "—";
            string ping = current is { PassedCount: > 0 } ? current.DisplayLatency : "—";
            HeroTelemetryText.Text = $"{elapsed:hh\\:mm\\:ss}  ·  {code}" + (ping == "—" ? "" : $"  ·  {ping}");
        }
        else if (current != null)
        {
            HeroTelemetryText.Text = current.PassedCount > 0
                ? $"{current.ShortCode} · {current.ScoreText} · {current.DisplayLatency}"
                : UiText.Format($"{current.ShortCode} · Готово к запуску");
        }
        else
        {
            HeroTelemetryText.Text = UiText.Get("Готово к запуску");
        }
    }

    private void UpdateFooterStatus()
    {
        string engine = _runner.IsRunning
            ? (_runner.CurrentPid is int pid ? $"WINWS2 PID {pid}" : "WINWS2 OK")
            : "WINWS2 IDLE";
        bool bridge = _tgProxy.IsRunning;
        TelegramAddress.Text = bridge ? UiText.Get("Мост включён") : UiText.Get("Подключить прокси");
        TelegramAddress.Foreground = bridge ? Accent : TelemetryGray;
        TelegramRightClickHint.Visibility = bridge ? Visibility.Visible : Visibility.Collapsed;
        ContextMenuService.SetIsEnabled(ConnectTelegramButton, bridge);
        ConnectTelegramButton.ToolTip = bridge
            ? UiText.Format($"SOCKS5  ·  127.0.0.1:{TelegramWsProxy.DefaultPort}\nНажмите для настройки Telegram. Правый клик — отключить мост.")
            : UiText.Get("Запустить мост и настроить прокси в Telegram Desktop");
        string tg = bridge ? $"TG-WS :{TelegramWsProxy.DefaultPort} ON" : "TG-WS OFF";
        FooterStatusText.Text = $"{engine}  ·  {tg}";
    }

    // One dispatcher callback per burst. Bound both the pending queue and the WPF document.
    private const int LogLimit = 256 * 1024;
    private readonly object _logLock = new();
    private readonly StringBuilder _pendingLog = new();
    private bool _flushScheduled, _logVisible;
    private int _logLength;
    private string _lastLine = "";

    private void AppendLog(string text)
    {
        lock (_logLock)
        {
            if (text.Length > 8192) text = text[..8192] + "…";
            _supportEvents.Observe(text);
            _lastLine = text;
            _pendingLog.AppendLine(text);
            if (_pendingLog.Length > LogLimit)
            {
                int start = LogLimit / 4;
                while (start < _pendingLog.Length && _pendingLog[start++] != '\n') { }
                _pendingLog.Remove(0, start);
            }
            if (!_logVisible || _flushScheduled) return;
            _flushScheduled = true;
        }
        Dispatcher.InvokeAsync(FlushLog, DispatcherPriority.Background);
    }

    private void FlushLog()
    {
        bool showDocument = LogPanel.Visibility == Visibility.Visible;
        string batch, latest;
        lock (_logLock)
        {
            _flushScheduled = false;
            if (!_logVisible || _pendingLog.Length == 0) return;
            latest = _lastLine;
            batch = showDocument ? _pendingLog.ToString() : "";
            if (showDocument)
            {
                _pendingLog.Clear();
                if (_pendingLog.Capacity > 32768) _pendingLog.Capacity = 4096;
            }
        }
        if (!showDocument) { LastLogTicker.Text = latest; return; }
        LogBox.AppendText(batch);
        _logLength += batch.Length;
        if (_logLength > LogLimit)
        {
            string text = LogBox.Text;
            int cut = text.IndexOf('\n', text.Length - LogLimit * 3 / 4);
            if (cut < 0) cut = Math.Max(0, text.Length - LogLimit * 3 / 4);
            LogBox.Text = text[(cut + 1)..];
            _logLength = text.Length - cut - 1;
        }
        if (LogPanel.IsVisible) LogBox.ScrollToEnd();
        LastLogTicker.Text = latest;
    }

    private void AiNoticeOk_Click(object sender, RoutedEventArgs e)
    {
        if (AiNotice.Visibility != Visibility.Visible) return;
        _settings.AiNoticeAccepted = true;
        bool saved = _settings.Save();
        SwitchTab(RightTab.Ai);
        (_rows.Length == 0 ? ServerRow : AddProfile).Focus();
        if (!saved) AiMessage(UiText.Get("Не удалось сохранить настройки. При следующем запуске памятка может появиться снова."), true);
    }

    private void GeminiButton_Click(object sender, RoutedEventArgs e) => SwitchTab(RightTab.Ai);

    private CancellationTokenSource? _pingTask;
    private AiServerView[] _rows = [];

    private void UpdateSiteCount()
    {
        if (_isLoaded)
        {
            _settings.AiSelectedSites = Selection().Select(site => site.Name).ToArray();
            if (!_settings.Save()) AiMessage(UiText.Get("Не удалось сохранить выбор нейросетей."), true);
        }
        SiteCount.Text = UiText.Format($"{Selection().Length} из {SitesGrid.Children.Count}");
    }

    private void AiBack_Click(object sender, RoutedEventArgs e)
    {
        if (VpnSitesPage.Visibility == Visibility.Visible && !CanLeaveVpnGroups()) return;
        if (VpnAppsPage.Visibility == Visibility.Visible && !CanLeaveVpnApps()) return;
        if (AiHome.Visibility == Visibility.Visible) SwitchTab(RightTab.Home);
        else ShowAiPage(AiHome);
    }

    private void AiHome_Click(object sender, RoutedEventArgs e) => ShowAiPage(AiHome);
    private void ShowImport_Click(object sender, RoutedEventArgs e) => ShowAiPage(AiImport);
    private void ShowServers_Click(object sender, RoutedEventArgs e) =>
        ShowAiPage(_rows.Length == 0 ? AiImport : AiList);

    private void ShowAiPage(FrameworkElement page)
    {
        if (page == AiHome) _subscriptionTask?.Cancel();
        VpnAppsPage.Visibility=page==VpnAppsPage ? Visibility.Visible : Visibility.Collapsed;
        VpnSitesPage.Visibility = page == VpnSitesPage ? Visibility.Visible : Visibility.Collapsed;
        AiHome.Visibility = page == AiHome ? Visibility.Visible : Visibility.Collapsed;
        AiList.Visibility = page == AiList ? Visibility.Visible : Visibility.Collapsed;
        AiImport.Visibility = page == AiImport ? Visibility.Visible : Visibility.Collapsed;
        if (page != VpnSitesPage) VpnSiteInput.Clear();
        if (page != AiImport) VpnKey.Clear();
        if (page != AiList)
        {
            _speedTask?.Cancel();
            if (_pendingServer != null)
            {
                _pendingServer = null;
                RefilterServers();
            }
            ServerSearch.Clear();
        }
        if (page == AiList)
        {
            if (Servers.SelectedItem != null) Servers.ScrollIntoView(Servers.SelectedItem);
            AiDetail.Text = "";
        }
        else if (page == AiImport)
        {
            VpnKey.Focus();
            AiDetail.Text = UiText.Get("Содержимое буфера читается только по нажатию «Из буфера».");
            AiDetail.Foreground = TelemetryGray;
        }
        else if (_aiTask == null && _tunnel == null)
        {
            AiDetail.Text = _profile == null ? UiText.Get("Добавьте профиль для подключения.") : VpnConnectHint;
            AiDetail.Foreground = TelemetryGray;
        }
        UpdateVpnModeControls();
        if (page==VpnSitesPage) PrepareVpnGroups();
        if (page==VpnAppsPage) PrepareVpnApps();
        _ = RefreshLatencyAsync();
    }

    private void Ping_Click(object sender, RoutedEventArgs e) => _ = RefreshLatencyAsync(true);

    private async Task RefreshLatencyAsync(bool force = false)
    {
        _pingTask?.Cancel();
        if (AiPanel.Visibility != Visibility.Visible || AiImport.Visibility == Visibility.Visible || ServerSwitchBusy || ServerSpeedBusy) return;
        var groups = _rows.Where(row => (AiList.Visibility == Visibility.Visible ? row.Source == ViewedGroup?.Id : row.Index == _profiles?.Selected)
            && (force || row.LastTest == 0 || Environment.TickCount64 - row.LastTest > 60000))
            .GroupBy(row => row.Endpoint).ToArray();
        RefreshPing.IsEnabled = groups.Length == 0 && !ServerSwitchBusy && !ServerSpeedBusy;
        if (groups.Length == 0) return;
        using var cancel = new CancellationTokenSource();
        _pingTask = cancel;
        int? physicalIndex = _tunnel?.PhysicalIndex;
        int? physicalV6Index = null;
        using var limit = new SemaphoreSlim(4);
        async Task Measure(IGrouping<(string Host, int Port), AiServerView> group)
        {
            await limit.WaitAsync(cancel.Token);
            try
            {
                foreach(var row in group) row.SetLatency(null,true);
                var delay = await AiServerView.MeasureAsync(group.Key, cancel.Token, group.Any(row => row.FromSubscription),
                    physicalIndex, physicalV6Index);
                if (!cancel.IsCancellationRequested)
                    foreach(var row in group) row.SetLatency(delay);
            }
            finally
            {
                if (cancel.IsCancellationRequested && _pingTask == cancel)
                    foreach (var row in group) if (row.LastTest == 0) row.SetLatency(null, cancelled:true);
                limit.Release();
            }
        }
        try
        {
            if (physicalIndex.HasValue)
                physicalV6Index = await Task.Run(() => AiServerView.IPv6Index(physicalIndex), cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            await Task.WhenAll(groups.Select(Measure));
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (_pingTask == cancel)
            {
                _pingTask = null;
                RefreshPing.IsEnabled = !ServerSpeedBusy && !ServerSwitchBusy;
                if (_sortByLatency && !cancel.IsCancellationRequested) RefilterServers();
            }
        }
    }

    private void VpnKey_Changed(object sender, RoutedEventArgs e)
    {
        if (KeyHint == null) return;
        using var secret = VpnKey.SecurePassword;
        KeyHint.Visibility = secret.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AiMessage(string text, bool error = false)
    {
        AiDetail.Foreground = error ? Amber : Accent;
        AiDetail.Text = text;
        AppendLog($"[{DateTime.Now:HH:mm:ss}] [VPN] {text}");
    }

    private AiServices.Profile? _profile;
    private AiTunnel? _tunnel;
    private CancellationTokenSource? _aiTask;
    private Task? _vpnCleanup;
    private bool _vpnTesting;
    private readonly Mutex _aiMutex = new(false, @"Local\ZapretUI.AiRouting");
    private bool _ownsAi;

    private bool AcquireAi()
    {
        if (_ownsAi) return true;
        try { return _ownsAi = _aiMutex.WaitOne(0); }
        catch (AbandonedMutexException) { return _ownsAi = true; }
    }

    private void ReleaseAi()
    {
        if (!_ownsAi || _video != null || _tunnel != null || _vpnCleanup != null) return;
        _aiMutex.ReleaseMutex();
        _ownsAi = false;
    }

    private void UpdateAi()
    {
        bool active = _tunnel?.Running == true, busy = _aiTask != null || _subscriptionTask != null || ServerSwitchBusy;
        if (_tunnel == null && !ServerSwitchBusy && _pendingServer != null)
        {
            _pendingServer = null;
            RefilterServers();
        }
        UpdateFeedControls();
        AddProfile.IsEnabled = PasteKey.IsEnabled = LoadKey.IsEnabled = VpnKey.IsEnabled = SitesGrid.IsEnabled = !active && !busy;
        Servers.IsEnabled = !busy && !ServerSpeedBusy;
        foreach (var row in _rows) row.SetActive(active && !ServerSwitchBusy && ReferenceEquals(row, CurrentServer.Content));
        SaveVpnSites.IsEnabled = !busy && !NetworkCheckBusy;
        UpdateVpnSaveLabel();
        TestAi.IsEnabled = active && !busy && !NetworkCheckBusy;
        bool cancelling = _aiTask?.IsCancellationRequested == true;
        AiConnect.Content = _vpnCleanup != null ? VpnText("Отключение…","Disconnecting…")
            : cancelling ? VpnText("Отмена…","Cancelling…")
            : _aiTask != null ? UiText.Get("Отменить") : active ? UiText.Get("Отключить")
            : busy ? UiText.Get("Отменить") : _profile == null ? UiText.Get("Добавить сервер") : UiText.Get("Подключить");
        AiWave.SetMode(busy ? ConnectionWave.Mode.Testing : active ? ConnectionWave.Mode.Online : ConnectionWave.Mode.Idle);
        AiConnect.Background = active ? new SolidColorBrush(Color.FromRgb(54, 30, 38)) : Accent;
        AiConnect.Foreground = new SolidColorBrush(active ? Color.FromRgb(255, 153, 166) : Color.FromRgb(5, 36, 29));
        AiConnect.BorderBrush = active ? new SolidColorBrush(Color.FromRgb(116, 56, 70)) : AiConnect.Background;
        ServerRow.IsEnabled = !busy;

        AiState.Text = _vpnCleanup != null || cancelling ? AiConnect.Content.ToString()
            : _subscriptionTask != null ? UiText.Get("Загрузка…") : _aiTask != null && !_vpnTesting ? UiText.Get("Подключение…")
            : busy ? UiText.Get("Проверка…") : active ? UiText.Get("Подключено") : UiText.Get("Отключено");
        GeminiState.Text = busy ? UiText.Get("Подключение…") : active ? UiText.Get("Подключено") : UiText.Get("VPN для сайтов и ИИ");
        AiState.Foreground = GeminiState.Foreground = busy ? Amber : active ? Accent : TelemetryGray;
        UpdateVpnModeControls();
        HomeBenchmark.ToolTip = BenchmarkButton.ToolTip = AdaptiveSetup.ToolTip = VpnCheckNotice;
        if (DnsOpen) UpdateDnsIntro();
        if (_queuedPower.HasValue && !VpnChangingRoutes && !NetworkCheckBusy) Dispatcher.InvokeAsync(RunQueuedPower);
    }

    private AiProfiles? _profiles;
    private bool _changingServer;

    private void EnsureServersLoaded()
    {
        if (_profiles != null) return;
        try
        {
            _profiles = new AiProfiles();
            RefreshServers();
            if (_profile != null) AiDetail.Text = VpnConnectHint;
        }
        catch (Exception)
        {
            AiMessage(UiText.Get("Не удалось открыть хранилище профилей Windows. Сохранённые данные не изменены."),true);
        }
    }

    private sealed record ServerGroup(int Id, string Title, int Count)
    {
        public string Caption => Id == 0 ? UiText.Get("Вручную") : UiText.Format($"Подписка №{Id}");
    }

    private ServerGroup? ViewedGroup => FeedPicker.SelectedItem as ServerGroup;
    private AiProfiles.Feed? ViewedFeed => ViewedGroup is { Id: > 0 } group ? _profiles?.FindFeed(group.Id) : null;

    private void RefreshServers(int? viewedSource = null)
    {
        if (_profiles == null) return;
        _changingServer = true;
        try
        {
            _pendingServer = null;
            _serverEntries = _profiles.Entries.ToArray();
            _rows = _serverEntries.Select((e,i) => new AiServerView(e,i)).ToArray();
            var groups = _rows.GroupBy(row => row.Source).OrderBy(g => g.Key == 0).ThenBy(g => g.Key)
                .Select(g => new ServerGroup(g.Key, _profiles.FindFeed(g.Key) is { } feed
                    ? new Uri(feed.Address).IdnHost : UiText.Get("Отдельные ключи"), g.Count())).ToArray();
            int subscriptions = groups.Count(g => g.Id > 0);
            FeedPicker.ItemsSource = groups;
            FeedPicker.Visibility = OpenFeeds.Visibility = subscriptions > 0 ? Visibility.Visible : Visibility.Collapsed;
            OpenFeeds.Content = UiText.Format($"Подписки  ·  {subscriptions}");
            FeedPicker.SelectedItem = groups.FirstOrDefault(g => g.Id == viewedSource)
                ?? groups.FirstOrDefault(g => g.Id == _profiles.SelectedSource) ?? groups.FirstOrDefault();
            FilterServers();
            NoServer.Visibility = _rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            CurrentServer.Visibility = _rows.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateCurrentServer();
        }
        finally { _changingServer = false; UpdateAi(); }
    }

    private void UpdateCurrentServer()
    {
        if (_profiles == null) return;
        int index = _profiles.Selected;
        _profile = index < 0 ? null : AiServices.Parse(_profiles.Entries[index].Key) with { Subscription = _profiles.Entries[index].Source != 0 };
        CurrentServer.Content = index < 0 ? null : _rows[index];
        ServerHeading.Text = _profiles.CurrentFeed is { } feed
            ? $"№{feed.Id}  ·  {new Uri(feed.Address).IdnHost}" : UiText.Get("VPN-сервер");
    }

    private bool _sortByLatency;

    private void SortServers_Click(object sender, RoutedEventArgs e)
    {
        _sortBySpeed = false;
        _sortByLatency = !_sortByLatency;
        UpdateServerSort();
        RefilterServers();
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        ServerSearch.Clear();
        ServerSearch.Focus();
    }

    private void ServerSearch_Changed(object sender, TextChangedEventArgs e)
    {
        bool empty = ServerSearch.Text.Length == 0;
        SearchHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearSearch.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        if (!_changingServer && _isLoaded) RefilterServers();
    }

    private void RefilterServers()
    {
        _changingServer = true;
        try { FilterServers(scrollToSelection: false); }
        finally { _changingServer = false; }
        UpdateFeedControls();
    }

    private void FilterServers(bool scrollToSelection = true)
    {
        int source = ViewedGroup?.Id ?? 0;
        var terms = ServerSearch.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var matches = _rows.Where(row => row.Source == source && row.Matches(terms));
        if (_sortByLatency) matches = matches.OrderBy(row => row.LatencyMs ?? int.MaxValue);
        else if (_sortBySpeed) matches = matches.OrderByDescending(row => row.SpeedMbps ?? -1);
        var visible = matches.ToArray();
        NoMatches.Visibility = visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Servers.ItemsSource = visible;
        int? selected = _pendingServer?.Index ?? (_tunnel != null ? (CurrentServer.Content as AiServerView)?.Index : _profiles?.Selected);
        Servers.SelectedItem = visible.FirstOrDefault(row => row.Index == selected);
        ServerCount.Text = UiText.Format($"Серверы  ·  {visible.Length}");
        if (FeedPicker.SelectedItem != null) FeedPicker.ScrollIntoView(FeedPicker.SelectedItem);
        if (visible.Length > 0) Servers.ScrollIntoView(scrollToSelection ? Servers.SelectedItem ?? visible[0] : visible[0]);
    }

    private void FeedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_changingServer || ViewedGroup == null) return;
        _changingServer = true;
        try { _pendingServer = null; ServerSearch.Clear(); FilterServers(); }
        finally { _changingServer = false; }
        UpdateFeedControls();
        ShowAiPage(AiList);
    }

    private void ServerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_changingServer || Servers.SelectedItem is not AiServerView row || _profiles == null || ServerSwitchBusy) return;
        if (_tunnel?.Running == true)
        {
            _pendingServer = ReferenceEquals(row, CurrentServer.Content) ? null : row;
            UpdateFeedControls();
            return;
        }
        try
        {
            var selected = AiServices.Parse(_profiles.Entries[row.Index].Key) with { Subscription = row.FromSubscription };
            _profiles.Select(row.Index);
            _profile = selected;
            CurrentServer.Content = row;
            ServerHeading.Text = ViewedFeed is { } feed ? $"№{feed.Id}  ·  {new Uri(feed.Address).IdnHost}" : UiText.Get("VPN-сервер");
            VpnKey.Clear();
            AiDetail.Text = "";
            UpdateAi();
        }
        catch (Exception)
        {
            _changingServer = true;
            Servers.SelectedItem = Servers.Items.OfType<AiServerView>().FirstOrDefault(r => r.Index == _profiles.Selected);
            _changingServer = false;
            AiMessage(UiText.Get("Не удалось выбрать сервер. Проверьте доступ к хранилищу профилей."),true);
        }
    }

    private bool LoadProfile(string input)
    {
        try
        {
            if (_profiles == null) throw new AiServices.ConfigError(UiText.Get("Хранилище профилей Windows недоступно."));
            var report = _profiles.Import(input);
            RefreshServers();
            ShowAiPage(report.Added > 1 ? AiList : AiHome);
            string message = report.Added == 0 ? UiText.Get("Такой ключ уже есть. Сервер выбран.") : UiText.Format($"Добавлено серверов: {report.Added}.");
            if (report.Invalid > 0) message += UiText.Format($" Пропущено неподдерживаемых записей: {report.Invalid}.");
            AiMessage(message,report.Invalid > 0);
            return true;
        }
        catch (AiServices.ConfigError ex) { AiMessage(ex.Message, true); return false; }
        catch (Exception) { AiMessage(UiText.Get("Ошибка сохранения профиля. Проверьте доступ к хранилищу Windows."),true); return false; }
        finally { VpnKey.Clear(); UpdateAi(); }
    }

    private CancellationTokenSource? _subscriptionTask;

    private void UpdateFeedControls()
    {
        var current = ViewedFeed;
        FeedPanel.Visibility = current == null ? Visibility.Collapsed : Visibility.Visible;
        if (current != null)
            FeedTitle.Text = UiText.Format($"Обновлено {current.Updated.ToLocalTime():dd.MM HH:mm}");
        bool canBrowse = _subscriptionTask == null && _aiTask == null && !ServerSwitchBusy && !ServerSpeedBusy;
        bool editable = canBrowse && _tunnel == null;
        FeedPicker.IsEnabled = OpenFeeds.IsEnabled = canBrowse;
        AddListProfile.IsEnabled = editable;
        SyncFeed.IsEnabled = RemoveFeed.IsEnabled = editable && current != null;
        ForgetKey.IsEnabled = editable && Servers.SelectedItem != null;
        // Keep cancellation and manual disconnect available while testing a selective connection.
        bool blockStart = NetworkCheckBusy && _profile != null && _tunnel == null && _aiTask == null;
        AiConnect.ToolTip = blockStart ? VpnStartBlockedNotice : null;
        ToolTipService.SetShowOnDisabled(AiConnect, blockStart);
        AiConnect.IsEnabled = !blockStart && _subscriptionTask == null && !ServerSwitchBusy && _vpnCleanup == null &&
            _aiTask?.IsCancellationRequested != true && (!ServerSpeedBusy || _tunnel != null);
        UpdateServerTools(canBrowse);
    }

    private void ImportKey_Click(object sender, RoutedEventArgs e) => ImportValue(VpnKey.Password);

    private void PasteKey_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!Clipboard.ContainsText()) { AiMessage(UiText.Get("В буфере нет текста."),true); return; }
            ImportValue(Clipboard.GetText());
        }
        catch (Exception) { AiMessage(UiText.Get("Не удалось прочитать буфер обмена."),true); }
    }

    private void SyncFeed_Click(object sender, RoutedEventArgs e)
    {
        if (ViewedFeed is { } current) ImportValue(current.Address, current.Id);
    }

    private async void ImportValue(string value, int? refreshing = null)
    {
        if (_subscriptionTask != null || _tunnel != null || _aiTask != null) return;
        var text = value.Trim().TrimStart('\uFEFF');
        if (!text.StartsWith("https:",StringComparison.OrdinalIgnoreCase) &&
            !text.StartsWith("http:",StringComparison.OrdinalIgnoreCase))
        {
            LoadProfile(value);
            return;
        }

        VpnKey.Clear();
        _pingTask?.Cancel();
        using var task = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        _subscriptionTask = task;
        UpdateAi();
        AiMessage(UiText.Get("Загружаю подписку по HTTPS…"));
        try
        {
            if (_profiles == null) throw new AiServices.ConfigError(UiText.Get("Хранилище профилей недоступно."));
            var address = AiSubscription.Address(text);
            var body = await AiSubscription.LoadAsync(address, task.Token);
            task.Token.ThrowIfCancellationRequested();
            var result = _profiles.Sync(address,body, refreshing.HasValue);
            RefreshServers(refreshing);
            ShowAiPage(AiList);
            string skipped = result.Skipped == 0 ? "" : UiText.Format($" Пропущено записей: {result.Skipped}.");
            AiMessage(UiText.Format($"Подписка обновлена. Серверов: {result.Count}.") + skipped,result.Skipped > 0);
        }
        catch (AiServices.ConfigError ex) { AiMessage(ex.Message,true); }
        catch (OperationCanceledException)
        {
            if (AiPanel.IsVisible && (AiList.IsVisible || AiImport.IsVisible))
                AiMessage(UiText.Get("Загрузка прервана или истекло время ожидания. Серверы сохранены."), true);
        }
        catch (System.Net.Http.HttpRequestException)
        {
            AiMessage(UiText.Get("Не удалось загрузить подписку. Проверьте сеть, сертификат и размер ответа до 2 МБ."),true);
        }
        catch (Exception) { AiMessage(UiText.Get("Не удалось прочитать или сохранить подписку. Проверьте формат ответа."),true); }
        finally
        {
            _subscriptionTask = null;
            UpdateAi();
        }
    }

    private void RemoveFeed_Click(object sender, RoutedEventArgs e)
    {
        if (_profiles == null || ViewedFeed is not { } current || ViewedGroup is not { } group ||
            _subscriptionTask != null || _tunnel != null || _aiTask != null) return;
        if (MessageBox.Show(this, UiText.Format($"Удалить подписку №{group.Id} ({group.Title}) из ZapretUI?\n\nБудут удалены все её серверы ({group.Count}). Оплата у провайдера не отменяется."),
            "VPN",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
        try
        {
            _profiles.RemoveFeed(current.Id);
            RefreshServers();
            ShowAiPage(_rows.Length == 0 ? AiHome : AiList);
            AiMessage(UiText.Get("Подписка удалена из ZapretUI."));
        }
        catch(Exception) { AiMessage(UiText.Get("Не удалось удалить подписку."),true); }
    }

    private void ForgetKey_Click(object sender, RoutedEventArgs e)
    {
        if (_profiles == null || Servers.SelectedItem is not AiServerView row || _subscriptionTask != null ||
            _tunnel != null || _aiTask != null) return;
        if (ViewedGroup is { Id: > 0, Count: 1 }) { RemoveFeed_Click(sender,e); return; }
        string question = row.FromSubscription
            ? UiText.Get("Удалить этот сервер? При обновлении подписки он может появиться снова.")
            : UiText.Get("Удалить выбранный ключ из сохранённых профилей?");
        if (MessageBox.Show(this, question, "VPN",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            _profiles.Remove(row.Index);
            VpnKey.Clear();
            RefreshServers();
            ShowAiPage(_rows.Length == 0 ? AiHome : AiList);
            AiMessage(UiText.Get("Профиль удалён."));
        }
        catch (Exception) { AiMessage(UiText.Get("Не удалось удалить профиль."),true); }
    }

    private AiServices.Site[] Selection() => SitesGrid.Children.OfType<CheckBox>()
        .Where(c => c.IsChecked == true).Select(c => (AiServices.Site)c.Tag).ToArray();

    private async Task DisconnectAiAsync()
    {
        if (_vpnCleanup != null || _exiting) return;
        _aiTask?.Cancel();
        using var stopping = new CancellationTokenSource();
        _aiTask = stopping;
        var old = _tunnel;
        _tunnel = null;
        _vpnTesting = false;
        // PAC and the routing mutex belong to this dispatcher. The service and
        // Xray can take seconds to finish and must never block the dispatcher.
        string? cleanupError = null;
        string recoveryHint = UiText.Get("Не удалось восстановить настройки. Проверьте hosts и прокси Windows.");
        try
        {
            try { DisableVpnRoutes(); }
            catch (Exception) { cleanupError = recoveryHint; }
            if (old != null)
            {
                _vpnCleanup = Task.Run(old.Dispose);
                UpdateAi();
                try { await _vpnCleanup; }
                catch (AiServices.ConfigError ex) { cleanupError ??= ex.Message; }
                catch (Exception) { cleanupError ??= recoveryHint; }
            }
            if (!_exiting)
                AiMessage(cleanupError ?? UiText.Get("Ядро остановлено."), cleanupError != null);
        }
        finally
        {
            _vpnCleanup = null;
            _aiTask = null;
            if (!_exiting)
            {
                ReleaseAi();
                if (_refreshAfterDisconnect && !ServerSwitchBusy) ReloadUpdatedProfiles();
                UpdateAi();
            }
        }
    }

    private async void AiConnect_Click(object sender, RoutedEventArgs e)
    {
        if (_exiting || ServerSwitchBusy || _vpnCleanup != null || _aiTask?.IsCancellationRequested == true) return;
        if (_subscriptionTask != null) { _subscriptionTask.Cancel(); return; }
        _vpnUserAction++;
        // A tunnel object exists during startup too. Only its owner can tear it down.
        if (_aiTask != null) { _aiTask.Cancel(); UpdateAi(); return; }
        if (_tunnel != null) { CancelServerMeasurements(); await DisconnectAiAsync(); return; }
        if (_profile == null) { ShowAiPage(AiImport); return; }
        await ConnectAiAsync();
    }

    private void RecoverAiRoute()
    {
        if (AiRouting.Recover())
            AppendLog(UiText.Get("[VPN] Отключён оставшийся после завершения ZapretUI локальный сценарий прокси."));
    }

    private async Task ConnectAiAsync()
    {
        var sites = Selection();
        if (VpnFullMode) sites=[];
        if (!HasVpnSelection) { AiMessage(UiText.Get("Выберите сервис, группу сайтов или приложение."), true); return; }
        if (_exiting || _tunnel!=null || _aiTask!=null) return;
        if (NetworkCheckBusy)
        {
            AiMessage(VpnStartBlockedNotice, true);
            return;
        }
        if (!AcquireAi()) { AiMessage(UiText.Get("Другой экземпляр ZapretUI управляет VPN."), true); return; }
        long action = _vpnUserAction;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(VpnFullMode || VpnHasApps ? 32 : 12));
        _aiTask = cancel;
        AiTunnel? tunnel = null;
        try
        {
            tunnel = _tunnel = new AiTunnel();
            UpdateAi();
            AiMessage(UiText.Get("Запускаю локальный VPN…"));
            if (_routing == null) RecoverAiRoute();
            var domains = AiServices.DomainsFor(sites);
            if (AiDesktop.Selected(domains))
            {
                tunnel.Step = AiTunnel.StartupStep.Service;
                await Task.Run(BrokerClient.ClearDesktop, cancel.Token);
                cancel.Token.ThrowIfCancellationRequested();
            }
            tunnel.RouteSeen += domain => Dispatcher.InvokeAsync(() =>
            {
                if (_tunnel != tunnel) return;
                AppendLog(UiText.Format($"[{DateTime.Now:HH:mm:ss}] [VPN / маршрут] {domain} → VPN · локальное приложение"));
            });
            tunnel.Exited += () => Dispatcher.InvokeAsync(async () =>
            {
                if (_tunnel != tunnel) return;
                await DisconnectAiAsync();
                if (!_exiting) AiMessage(tunnel.AdapterLost && tunnel.UsesAppRouter
                    ? VpnText("[VPN] Остановлена маршрутизация программ. Переподключите VPN.",
                        "[VPN] App routing stopped. Reconnect your VPN.")
                    : tunnel.AdapterLost
                    ? VpnText("[AI_ADAPTER] Пропала связь с VPN-адаптером. Подключитесь снова.",
                        "[AI_ADAPTER] Lost the VPN adapter. Please reconnect.")
                    : UiText.Get("Ядро VPN завершило работу. Проверьте ключ и транспорт."), true);
            });
            var routes=VpnFullMode ? Array.Empty<string>() : VpnSites.Routes(domains,_customSites);
            await tunnel.StartAsync(_profile!, routes, () => EnableVpnRoutes(routes), cancel.Token, domains,
                VpnFullMode, VpnFullMode ? [] : _settings.VpnApplications);
            cancel.Token.ThrowIfCancellationRequested();
            if (AiDesktop.HasOpenAI(domains))
                AppendLog(UiText.Get("[VPN / OpenAI] Маршрут приложений включён. HTTPS и WebSocket · TCP 443."));
            if(VpnFullMode)
                AiMessage(VpnText("Полный VPN включён. Интернет-трафик Windows направлен через сервер.", "Full VPN connected. Windows internet traffic is routed through the server."));
            else AiMessage(UiText.Get("Включено для ") + string.Join(", ", sites.Select(s => s.Name).Concat(_customSites.Length>0 ? new[]{CustomLabel} : Array.Empty<string>()).Concat(VpnHasApps ? new[]{AppsLabel} : Array.Empty<string>())) +
                UiText.Get(". Маршрут действует для новых соединений."));
        }
        catch (Exception ex)
        {
            if (_tunnel != tunnel) return;
            string message = AiTunnel.Failure(tunnel?.Step ?? AiTunnel.StartupStep.Core,ex,UiText.English);
            bool cancelled = cancel.IsCancellationRequested && _vpnUserAction != action;
            if (!cancelled && ex is OperationCanceledException)
                message = VpnText("Не удалось подключить VPN за отведённое время. Повторите попытку.",
                    "The VPN connection timed out. Please try again.");
            await DisconnectAiAsync();
            if (!_exiting) AiMessage(cancelled ? UiText.Get("Запуск прерван.") : message, !cancelled);
        }
        finally { if (_aiTask == cancel) { _aiTask = null; UpdateAi(); } }
    }

    private async void TestAi_Click(object sender, RoutedEventArgs e)
    {
        if (_tunnel is not { Running:true } tunnel || _aiTask != null) return;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        long action = _vpnUserAction;
        _vpnTesting = true;
        _aiTask = cancel;
        UpdateAi();
        AiMessage(UiText.Get("Проверяю HTTPS через ваш сервер без входа в аккаунт…"));
        async Task<(string Message, bool Warning)> Test(string name, string domain)
        {
            try
            {
                int status = await tunnel.TestAsync(domain, cancel.Token);
                return ($"{name} HTTP {status}", status != 200);
            }
            catch (OperationCanceledException) { return (UiText.Format($"{name} тайм-аут"), true); }
            catch (Exception) { return (UiText.Format($"{name} нет ответа"), true); }
        }
        try
        {
            var selected = Selection();
            if(tunnel.UsesAdapter || tunnel.UsesAppRouter)
            {
                bool ready;
                try {ready=await AiTunnel.AdapterReadyAsync(cancel.Token);}
                catch {ready=false;}
                if (_aiTask!=cancel || cancel.IsCancellationRequested) return;
                var result=await Test("VPN","speed.cloudflare.com");
                var state=tunnel.UsesAppRouter
                    ? ready ? VpnText("Фильтр приложений запущен","App filter running") : VpnText("Фильтр приложений недоступен","App filter unavailable")
                    : ready ? VpnText("Адаптер работает","Adapter ready") : VpnText("Адаптер недоступен","Adapter unavailable");
                if (_aiTask==cancel && !cancel.IsCancellationRequested)
                    AiMessage(state +
                        " · " + result.Message + VpnText(". Проверьте новое соединение в приложении.",". Check a new connection in your app."), !ready || result.Warning);
                return;
            }
            if(selected.Length==0)
            {
                AiMessage(UiText.Get("Проверка доступна для встроенных сервисов. Свои сайты откройте в браузере."));
                return;
            }
            var results = await Task.WhenAll(selected.Select(s => Test(s.Name, s.Domains[0])));
            if (_aiTask == cancel && !cancel.IsCancellationRequested) AiMessage(string.Join(" · ", results.Select(x => x.Message)) + UiText.Get(". Доступ к чату не проверен."),
                results.Any(x => x.Warning));
        }
        finally
        {
            if (_aiTask == cancel && !_exiting)
            {
                _aiTask = null;
                _vpnTesting = false;
                if (cancel.IsCancellationRequested && _tunnel == tunnel)
                    AiMessage(action != _vpnUserAction
                        ? VpnText("Проверка отменена. VPN остаётся подключён.","Test cancelled. VPN remains connected.")
                        : VpnText("Время проверки истекло.","The check timed out."), action == _vpnUserAction);
                UpdateAi();
            }
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;
        if (_domainsDirty && MessageBox.Show(this, UiText.Get("Есть несохранённые изменения доменов. Закрыть без сохранения?"),
            "ZapretUI", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
    }

    // Closing can be cancelled. Only release resources after WPF commits to closing.
    protected override void OnClosed(EventArgs e)
    {
        try
        {
            _exiting = true;
            CancelServerMeasurements();
            _healthTask?.Cancel();
            _releaseTimer.Stop();
            _releaseLifetime.Cancel();
            _sampleTimer.Stop();
            _feedTimer.Stop();
            _backgroundSync?.Cancel();
            DisposeTray();
            _runner.LogReceived -= OnLogReceived;
            _runner.StateChanged -= OnStateChanged;
            _tgProxy.LogReceived -= OnLogReceived;
            _uptimeTimer.Stop();
            _benchmarkCts?.Cancel();
            _pingTask?.Cancel();
            _subscriptionTask?.Cancel();
            _aiTask?.Cancel();
            // Only wait on the worker itself at final shutdown, never its UI continuation.
            try { _vpnCleanup?.GetAwaiter().GetResult(); } catch (Exception) { }
            if (_tunnel != null)
            {
                var old = _tunnel;
                _tunnel = null;
                try { DisableVpnRoutes(); } catch (Exception) { }
                try { old.Dispose(); } catch (Exception) { }
            }
            _vpnCleanup = null;
            SyncVideo(false);
            ReleaseAi();
            _profile = null;
            VpnKey.Clear();
        }
        finally
        {
            _aiMutex.Dispose();
            _tgProxy.Dispose();
            _runner.Dispose();
            BrokerClient.Close();
            _appLifetime.Dispose();
            LaunchVerifiedSetup();
            base.OnClosed(e);
        }
    }
}
