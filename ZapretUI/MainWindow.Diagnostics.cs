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
            var sites=ai ? Selection() : Array.Empty<AiServices.Site>();
            int port=_tunnel?.Port ?? 0;
            var domains=AiServices.DomainsFor(sites);
            var activeVpn = ai ? _vpnDomains : Array.Empty<string>();
            var selected=StrategyList.SelectedItem as StrategyItem;
            var strategy=new HealthItem(UiText.English ? "Strategy" : "Стратегия",
                (UiText.English ? "Active / selected" : "Активна / выбрана") +
                $" · {HealthCheck.Code(pid.HasValue ? _activeStrategy?.ShortCode : null)} / {HealthCheck.Code(selected?.ShortCode)} · GameFilter {(GameFilterCheck.IsChecked==true?"ON":"OFF")} · YT-proxy {(_settings.YouTubeRelayEnabled?"ON":"OFF")}", HealthLevel.Info);
            var tested=_strategies.Where(s=>s.Services.Length>0 || s.Plan!=null).Select(HealthCheck.StrategySummary).ToArray();
            var events=_supportEvents.Snapshot();
            var timeouts=_tgProxy.TimeoutSnapshot();
            var results = await Task.Run(() => {
                var rows=HealthCheck.Local(_runner.CoreDir,pid,bridge,route);
                rows.Add(strategy);
                rows.AddRange(HealthCheck.Support(_runner.CoreDir,UserIncludePath,UserExcludePath,domains,ai,port,activeVpn));
                rows.Add(new HealthItem(UiText.Get("Сайты через VPN"),_customSites.Length.ToString(),HealthLevel.Info));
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
