using System.Windows;
using ZapretUI.Services;

namespace ZapretUI;

public partial class MainWindow
{
    private CancellationTokenSource? _healthTask;
    private string _healthReport = "";
    private bool _withNetwork, _withTransfers;
    private readonly SupportEvents _supportEvents = new();

    private void LogHealth_Click(object sender, RoutedEventArgs e)
    {
        if (GuideLayer.Visibility == Visibility.Visible) CloseGuide();
        SwitchTab(RightTab.Settings);
        HealthChoice.IsChecked = true;
        HealthChoice.Focus();
    }

    private void HealthRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (_healthTask is null) RefreshHealth(_withNetwork, _withTransfers);
        else
        {
            HealthRefresh.IsEnabled = false;
            _healthTask.Cancel();
        }
    }
    private void HealthTransfer_Click(object sender, RoutedEventArgs e) => RefreshHealth(true, true);
    private void HealthNetwork_Click(object sender, RoutedEventArgs e) => RefreshHealth(true);

    // Take one snapshot on the UI thread, before the background checks start.
    private List<HealthItem> VideoDiagnostics(bool running, bool full, int appCount, string[] vpn)
    {
        var relay = _video;
        bool requested = _settings.YouTubeRelayEnabled;
        bool excluded = _videoExclusions.Contains("googlevideo.com");
        bool expected = _settings.UseVideoRelay(running, _isBenchmarking, _exiting) && !excluded;
        string state = relay != null ? VpnText("Локальный прокси запущен", "Local proxy running")
            : !requested ? VpnText("Прокси остановлен", "Proxy stopped")
            : _isBenchmarking ? VpnText("Приостановлен на время проверки стратегий", "Paused during the strategy test")
            : !running ? VpnText("Ожидает запуска стратегии", "Waiting for a strategy to start")
            : excluded ? VpnText("Видеосерверы исключены в «Доменах»", "Video servers excluded in Domains")
            : VpnText("Прокси не запустился. Проверьте журнал", "Proxy did not start. Check the log");
        var rows = new List<HealthItem>
        {
            new("YouTube · " + VpnText("прокси", "proxy"),
                (requested ? VpnText("Настройка включена", "Setting enabled") : VpnText("Настройка выключена", "Setting disabled"))
                + " · " + state, expected == (relay != null) ? HealthLevel.Info : HealthLevel.Warning)
        };
        if (relay == null) return rows;
        if (relay.PagesPaused)
            rows.Add(new("YouTube · DNS", VpnText(
                "Пока VPN подключён для отдельных приложений, адрес страницы определяет браузер. Прокси видеосерверов продолжает работать.",
                "While per-app VPN is connected, the browser resolves the page address. The video server proxy remains active."), HealthLevel.Info));
        var stats = relay.Snapshot();
        if (stats.PageConnections > 0 || stats.PageDnsFailures > 0 || stats.PageTcpFailures > 0)
            rows.Add(new("YouTube · " + VpnText("страница", "page"), VpnText(
                $"Установлено TCP-соединений через прокси · {stats.PageConnections}. Ошибок DNS · {stats.PageDnsFailures}, TCP · {stats.PageTcpFailures}.",
                $"TCP connections through the proxy · {stats.PageConnections}. DNS failures · {stats.PageDnsFailures}, TCP failures · {stats.PageTcpFailures}."), HealthLevel.Info));
        rows.Add(new("YouTube · " + VpnText("за сеанс", "this session"), VpnText(
            $"Подключений к прокси · {stats.Connections}. Крупных ответов · {stats.LargeReplies}. Объединено запросов DNS · {stats.SharedDns}.",
            $"Proxy connections · {stats.Connections}. Large replies · {stats.LargeReplies}. Coalesced DNS lookups · {stats.SharedDns}."), HealthLevel.Info));
        rows.Add(new("YouTube · " + VpnText("задержки", "delays"), VpnText(
            $"Ошибок DNS · {stats.DnsFailures}, TCP · {stats.TcpFailures}. Без ответа · {stats.NoReply}. Пауз после первых данных · {stats.PartialPauses}.",
            $"DNS failures · {stats.DnsFailures}, TCP failures · {stats.TcpFailures}. No reply · {stats.NoReply}. Pauses after initial data · {stats.PartialPauses}."), HealthLevel.Info));
        rows.Add(new("YouTube · " + VpnText("повторы", "retries"), VpnText(
            $"Отклонено или закрыто соединений с временно пропущенными узлами · {stats.Repeats}. Крупных ответов от другого узла после задержки · {stats.Recovered}. Начало воспроизведения не проверялось.",
            $"Connections refused or closed during cooldown · {stats.Repeats}. Large replies from another server after a delay · {stats.Recovered}. Playback was not tested."), HealthLevel.Info));
        rows.Add(new("YouTube · TLS", VpnText(
            $"Тайм-ауты начального обмена TLS · {stats.HandshakeTimeouts}. После задержки на двух узлах разрешено повторных подключений · {stats.RetryAdmissions}. Из них с крупным ответом · {stats.RetryResponses}.",
            $"Timeouts during the initial TLS exchange · {stats.HandshakeTimeouts}. Retries allowed after two servers stalled · {stats.RetryAdmissions}. Of these, connections with a large response · {stats.RetryResponses}."), HealthLevel.Info));
        if (relay.RecentStall() != null)
            rows.Add(new("YouTube · Adaptive", VpnText(
                "Видеосерверы несколько раз не ответили вовремя. Запустите подбор Adaptive сейчас, чтобы проверить недавнее подключение на разных стратегиях.",
                "Repeated video server timeouts. Run Adaptive now to compare strategies on a recent video connection."), HealthLevel.Warning));
        if (!full && VpnSites.OverridesVideoRelay(vpn))
            rows.Add(new("YouTube · VPN", VpnText(
                "Для выбранных видеосерверов правило группы VPN имеет приоритет над локальным прокси.",
                "The VPN site group takes precedence over the local proxy for selected video servers."), HealthLevel.Info));
        if (appCount > 0 && !vpn.Contains("googlevideo.com", StringComparer.OrdinalIgnoreCase))
            rows.Add(new("YouTube · EXE", VpnText(
                "Если браузер выбран в «Приложениях», локальный прокси может загружать видео вне VPN. Для передачи через VPN добавьте googlevideo.com в активную группу сайтов.",
                "If your browser is selected in Apps, the local proxy may load video outside the VPN. To route it through the VPN, add googlevideo.com to an active site group."), HealthLevel.Info));
        return rows;
    }

    private async void RefreshHealth(bool network, bool transfers = false)
    {
        _healthTask?.Cancel();
        using var task = new CancellationTokenSource();
        _healthTask = task;
        _withNetwork = network;
        _withTransfers = transfers;
        _healthReport = "";
        HealthRefresh.Content = network ? UiText.Get("Отменить") : UiText.Get("Проверить снова");
        HealthRefresh.IsEnabled = network;
        HealthTransfer.IsEnabled = HealthNetwork.IsEnabled = HealthCopy.IsEnabled = HealthSave.IsEnabled = false;
        HealthRows.ItemsSource = null;
        HealthTitle.Text = UiText.English ? "Running checks…" : "Идёт проверка…";
        HealthSummary.Text = network ? "DNS  ·  TCP  ·  TLS" :
            UiText.English ? "Local checks only" : "Только на этом компьютере";
        try
        {
            var pid = _runner.CurrentPid;
            var bridge = _tgProxy.IsRunning;
            var route = _routing?.Url;
            var tunnel=_tunnel;
            bool ai=tunnel is { Running:true };
            bool full=ai && tunnel!.UsesAdapter;
            int appCount=ai && tunnel!.UsesAppRouter ? _settings.VpnApplications?.Length ?? 0 : 0;
            int siteCount=ai && !full ? _customSites.Length : 0;
            var sites=ai && !full ? Selection() : Array.Empty<AiServices.Site>();
            int port=_tunnel?.Port ?? 0;
            var domains=AiServices.DomainsFor(sites);
            var activeVpn = ai ? _vpnDomains : Array.Empty<string>();
            var selected=StrategyList.SelectedItem as StrategyItem;
            var strategy=new HealthItem(UiText.English ? "Strategy" : "Стратегия",
                (UiText.English ? "Active / selected" : "Активна / выбрана") +
                $" · {HealthCheck.Code(pid.HasValue ? _activeStrategy?.ShortCode : null)} / {HealthCheck.Code(selected?.ShortCode)} · GameFilter {(GameFilterCheck.IsChecked==true?"ON":"OFF")}", HealthLevel.Info);
            var video = VideoDiagnostics(pid.HasValue, full, appCount, activeVpn);
            var tested=_strategies.Where(s=>s.Services.Length>0 || s.Plan!=null).Select(HealthCheck.StrategySummary).ToArray();
            var events=_supportEvents.Snapshot();
            var timeouts=_tgProxy.TimeoutSnapshot();
            var results = await Task.Run(() => {
                var rows=HealthCheck.Local(_runner.CoreDir,pid,bridge,route);
                rows.Add(strategy);
                rows.AddRange(video);
                rows.AddRange(HealthCheck.Support(_runner.CoreDir,UserIncludePath,UserExcludePath,domains,ai,port,activeVpn));
                if (full)
                {
                    bool ready=VpnTunnel.Ready();
                    string label=UiText.Get("Полный VPN");
                    rows.Add(new HealthItem(label,ready
                        ? VpnText("Адаптер и маршруты IPv4 активны. Проверяйте новые подключения.", "Adapter and IPv4 routes active. Check new connections.")
                        : VpnText("Не подтверждены маршруты VPN. Переподключите VPN.", "VPN routes not confirmed. Reconnect VPN."),
                        ready ? HealthLevel.Ok : HealthLevel.Warning));
                }
                if (appCount > 0)
                {
                    bool ready;
                    try { ready=BrokerClient.Call(new(Operation.TunnelStatus)).Error == null; }
                    catch (System.IO.IOException) { ready=false; }
                    rows.Add(new HealthItem(UiText.Get("Приложения Windows") + " · " + appCount,ready
                        ? VpnText("Фильтр EXE запущен без смены маршрутов Windows. Откройте новое соединение в программе.",
                            "EXE filter running without changing Windows routes. Open a new connection in your app.")
                        : VpnText("Фильтр EXE недоступен. Переподключите VPN.", "EXE filter unavailable. Reconnect the VPN."),
                        ready ? HealthLevel.Info : HealthLevel.Warning));
                }
                if (!full) rows.Add(new HealthItem(UiText.Get("Сайты через VPN"),siteCount.ToString(),HealthLevel.Info));
                if (timeouts.Count > 0)
                    rows.Add(new HealthItem("Telegram · TCP",UiText.English
                        ? $"Direct timeouts · {timeouts.Count} · last at {timeouts.Last:HH:mm:ss}"
                        : $"Тайм-аутов прямого TCP · {timeouts.Count} · последний в {timeouts.Last:HH:mm:ss}", HealthLevel.Info));
                rows.Add(events);
                return rows;
            },task.Token);
            task.Token.ThrowIfCancellationRequested();
            HealthRows.ItemsSource = results.ToArray();
            if (network)
            {
                var probes=HealthCheck.Network(domains,task.Token);
                var vpn=Task.WhenAll(sites.Select(site=>HealthCheck.CheckAi(site,tunnel!.TestAsync,task.Token)));
                await Task.WhenAll(probes,vpn);
                task.Token.ThrowIfCancellationRequested();
                results.AddRange(await probes);
                results.AddRange(await vpn);
                if (transfers)
                {
                    HealthRows.ItemsSource = results.ToArray();
                    HealthTitle.Text = UiText.English ? "Checking data transfer…" : "Проверяем передачу данных…";
                    HealthSummary.Text = UiText.English ? "Pages, API and images" : "Страницы, API и изображения";
                    var downloads = await Task.Run(() => HealthCheck.Transfers(task.Token), task.Token);
                    task.Token.ThrowIfCancellationRequested();
                    results.InsertRange(0, downloads);
                }
                if(pid!=_runner.CurrentPid || tunnel!=_tunnel || bridge!=_tgProxy.IsRunning)
                    results.Add(new("ZapretUI",UiText.English ? "Connection changed. Repeat the check." : "Подключение изменилось. Повторите проверку.",HealthLevel.Warning));
            }
            results=results.OrderByDescending(row=>row.Warning).ToList();
            if(tested.Length>0) results.Add(new HealthItem(UiText.English ? "Strategy results" : "Результаты стратегий",
                "YT / YT-img / Discord / CDN / X\n"+string.Join("\n",tested),HealthLevel.Info));
            HealthRows.ItemsSource=results;
            int warnings = results.Count(r => r.Warning);
            HealthTitle.Text = warnings == 0
                ? UiText.English ? "No issues found" : "Проблем не обнаружено"
                : UiText.English ? $"Needs attention · {warnings}" : $"Требуют внимания · {warnings}";
            HealthSummary.Text = (UiText.English ? $"Checks · {results.Count}" : $"Проверок · {results.Count}") +
                $"   /   {DateTime.Now:HH:mm:ss}   /   " + (transfers ? UiText.Get("Глубокая проверка") : network ? (UiText.English ? "Network" : "Сеть") : UiText.English ? "Local" : "Локально");
            _healthReport = HealthCheck.Report(results,network,transfers);
            HealthCopy.IsEnabled = HealthSave.IsEnabled = true;
        }
        catch (OperationCanceledException) when (task.IsCancellationRequested)
        {
            if (_healthTask == task)
            {
                HealthTitle.Text = UiText.English ? "Check cancelled" : "Проверка отменена";
                HealthSummary.Text = "";
                HealthRows.ItemsSource = null;
            }
        }
        catch (Exception)
        {
            if (!task.IsCancellationRequested)
            {
                HealthTitle.Text = UiText.English ? "Check failed. Try again." : "Не удалось завершить проверку. Повторите попытку.";
                HealthSummary.Text = "";
            }
        }
        finally
        {
            if (_healthTask == task)
            {
                _healthTask = null;
                HealthRefresh.Content = network ? (UiText.English ? "Repeat all" : "Повторить всё") : UiText.Get("Проверить снова");
                HealthRefresh.IsEnabled = HealthTransfer.IsEnabled = HealthNetwork.IsEnabled = true;
            }
        }
    }

    private void HealthSave_Click(object sender, RoutedEventArgs e)
    {
        var report=_healthReport;
        try
        {
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (!System.IO.Path.IsPathFullyQualified(documents)) throw new System.IO.IOException();
            string name = $"ZapretUI-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.txt";
            string path = System.IO.Path.Combine(documents,name);
            using var lease = SafeFiles.Guard(path);
            SafeFiles.Create(path,System.Text.Encoding.UTF8.GetBytes(report));
            HealthSummary.Text = UiText.English ? $"Saved in Documents · {name}" : $"Сохранено в «Документы» · {name}";
        }
        catch(Exception)
        {
            HealthSummary.Text=UiText.English ? "Could not save. Copy the report." : "Не удалось сохранить. Скопируйте отчёт.";
        }
    }

    private void HealthCopy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_healthReport);
            HealthSummary.Text = UiText.English ? "Report copied" : "Отчёт скопирован";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            HealthSummary.Text = UiText.English ? "Clipboard busy. Try again." : "Буфер обмена занят. Повторите попытку.";
        }
    }
}
