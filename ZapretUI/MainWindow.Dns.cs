using System.Windows;
using System.Windows.Controls;
using ZapretUI.Services;

namespace ZapretUI;

public partial class MainWindow
{
    private DnsAdvice? _dnsAdvice;
    private DnsState _dnsState;
    private DnsProvider? _activeDns;
    private bool _dnsBusy;
    private int _dnsRevision;
    private string? _dnsMessage;
    private bool DnsCanRestore => _dnsState is DnsState.Active or DnsState.PreviousAdapter or DnsState.RestorePending;
    private bool DnsSupported => DnsAdapter.Supported && _dnsState != DnsState.Unsupported;
    private readonly Dictionary<string, DnsScore> _dnsScores = new();
    private DnsScore? _dnsBaseline;
    private Guid _dnsAdapter;
    private long _dnsStarted;
    private CancellationTokenSource? _dnsScan;
    private string? _dnsRunning;
    private bool DnsOpen => DnsPicker.Visibility == Visibility.Visible;
    private DnsProvider? _customDns;
    private bool _preferCustom;
    private bool CustomInvalid => CustomDnsInput.Text.Trim().Length != 0 && _customDns == null;
    private DnsScore? Recommendation
    {
        get
        {
            if (_dnsBaseline is not { Suspicious:false } || _dnsAdapter == Guid.Empty || CustomInvalid) return null;
            if (_preferCustom && _customDns != null)
                return _dnsScores.TryGetValue(_customDns.Id, out var score) && score.Eligible ? score : null;
            return DnsBenchmark.Best(_dnsScores.Values);
        }
    }

    private void CustomDns_Changed(object sender, TextChangedEventArgs e)
    {
        if (CustomDnsTest == null || _dnsBusy) return;
        ClearDnsResults();
        var value = CustomDnsInput.Text.Trim();
        _customDns = DnsCatalog.All.FirstOrDefault(p => p.Address(DnsAdapter.Encrypted) == value) ??
            DnsCatalog.Custom(value);
        _preferCustom = false;
        _dnsMessage = null;
        RenderDns();
    }

    private void UpdateDnsPlaceholder() =>
        CustomDnsHint.Visibility = CustomDnsInput.Text.Length == 0 && !CustomDnsInput.IsKeyboardFocusWithin
            ? Visibility.Visible : Visibility.Collapsed;

    private void CustomDns_Focus(object sender, DependencyPropertyChangedEventArgs e) => UpdateDnsPlaceholder();

    private void CustomDns_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        if (CustomDnsTest.IsEnabled) DnsRun_Click(CustomDnsTest, e);
    }

    private void RenderCustomDns(DnsProvider? best, bool testing)
    {
        var server = _customDns;
        bool running = testing && server != null && (_dnsRunning == null || _dnsRunning == server.Id);
        var score = server == null ? null : _dnsScores.GetValueOrDefault(server.Id);
        bool picked = !testing && best?.Custom == true;
        CustomDnsLabel.Text = DnsText("Свой DNS", "Custom DNS");
        CustomDnsInput.IsEnabled = !_dnsBusy;
        CustomDnsInput.ToolTip = DnsText("Один IPv4-адрес, например адрес роутера. Запросы идут без шифрования по UDP, порт 53.",
            "One IPv4 address, such as your router. DNS queries use unencrypted UDP on port 53.");
        UpdateDnsPlaceholder();
        CustomDnsRow.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty,
            picked ? "ThemeHighlight" : "ThemeEdge");
        CustomDnsRow.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty,
            picked ? "ThemeTint" : "ThemePanel");
        CustomDnsReplies.Text = score != null ? $"{score.Replies}/{DnsBenchmark.Attempts}" : running ? "…" : "—";
        CustomDnsReplies.Foreground = score == null ? MutedGray : score.Eligible ? StarkWhite : Amber;
        CustomDnsTime.Text = score is { MedianMs: > 0 } ? score.MedianMs + DnsText(" мс", " ms") : "—";
        CustomDnsTest.Content = DnsText("Проверить", "Test");
        CustomDnsTest.IsEnabled = !_dnsBusy && server != null;
        CustomDnsRow.ToolTip = score == null ? null : DnsDetails(score);
        if (CustomInvalid)
            DnsHint.Text = DnsText("Введите один IPv4-адрес без порта или очистите поле.", "Enter one IPv4 address without a port or clear the field.");
        else if (server is { Custom:false })
            DnsHint.Text = DnsText($"Этот адрес уже в списке. Будет проверен {ServerName(server)}.", $"This address is already listed. We'll test {ServerName(server)}.");
        else if (server != null)
            DnsHint.Text = DnsText("Свой DNS использует UDP без шифрования. Для выбора нужны 12 из 12 ответов.",
                "Custom DNS uses unencrypted UDP. All 12 replies are required.");
        DnsHint.Foreground = CustomInvalid ? Amber : TelemetryGray;
    }

    private static string DnsText(string ru, string en) => UiText.English ? en : ru;
    private static string ServerName(DnsProvider p) => p.Custom ? DnsText("Свой DNS", "Custom DNS")
        : p.Id == "yandex" ? DnsText("Яндекс DNS", p.Name) : p.Name;

    private void ClearDnsResults()
    {
        _dnsScores.Clear();
        _preferCustom = false;
        _dnsBaseline = null;
        _dnsAdapter = Guid.Empty;
        _dnsStarted = 0;
    }

    private void ShowDnsAdvice(DnsAdvice advice)
    {
        _dnsAdvice = advice;
        _dnsMessage = null;
        if (advice.Suggest || advice.Many || DnsCanRestore) DnsCard.Visibility = Visibility.Visible;
        RenderDns();
        RefreshDnsStatus();
    }

    private void DnsMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_isBenchmarking || _dnsBusy) return;
        if (sender == DnsDismiss) { DnsCard.Visibility = Visibility.Collapsed; return; }
        if (Environment.TickCount64 - _dnsStarted > 120_000) ClearDnsResults();
        _dnsMessage = null;
        DnsPicker.Visibility = Visibility.Visible;
        StrategyContent.Visibility = Visibility.Collapsed;
        RenderDns();
        RefreshDnsStatus();
    }

    private void DnsBack_Click(object sender, RoutedEventArgs e)
    {
        if (_dnsBusy) return;
        DnsPicker.Visibility = Visibility.Collapsed;
        StrategyContent.Visibility = Visibility.Visible;
        RenderDns();
    }

    private static (DnsState State, DnsProvider? Provider) SendDns(Operation op, Guid adapter = default, DnsProvider? provider = null)
    {
        try
        {
            var reply = BrokerClient.Call(new(op, Code: adapter == Guid.Empty ? null : adapter.ToString("N"),
                DnsId: provider?.Id ?? DnsCatalog.All[0].Id));
            return (reply.Dns ?? DnsState.Unsupported, DnsCatalog.Find(reply.DnsId));
        }
        catch { return (DnsState.Failed, null); }
    }

    private async void RefreshDnsStatus()
    {
        if (_dnsBusy || _exiting) return;
        var revision = ++_dnsRevision;
        var (state, provider) = await Task.Run(() => SendDns(Operation.DnsStatus));
        if (revision != _dnsRevision || _exiting || _isBenchmarking) return;
        if ((state is DnsState.Failed or DnsState.Unsupported) && DnsCanRestore)
            state = DnsState.RestorePending;
        if (state != _dnsState && (_dnsState == DnsState.Active || state == DnsState.Active))
        {
            _dnsMessage = null;
            ClearDnsResults();
        }
        _dnsState = state;
        _activeDns = provider;
        if (DnsCanRestore) DnsCard.Visibility = Visibility.Visible;
        RenderDns();
    }

    private void RenderDns()
    {
        var active = DnsCanRestore;
        var advice = _dnsAdvice;
        DnsBadge.Text = active ? "DNS  •" : "DNS";
        DnsBadge.Foreground = active ? Accent : StarkWhite;
        DnsMenu.ToolTip = DnsText("Проверить DNS-серверы", "Test DNS servers");
        DnsDismiss.ToolTip = DnsText("Скрыть подсказку", "Hide tip");
        System.Windows.Automation.AutomationProperties.SetName(DnsDismiss, DnsDismiss.ToolTip.ToString()!);
        DnsIcon.Text = _dnsState == DnsState.Active ? "\uE73E" : "\uE774";
        DnsApply.Content = active ? DnsText("Вернуть DNS", "Restore DNS") : DnsText("Подобрать DNS", "Find DNS");
        DnsApply.IsEnabled = DnsDismiss.IsEnabled = DnsMenu.IsEnabled = !_dnsBusy && !_isBenchmarking;
        string title = DnsText("Проверка DNS", "DNS test");
        string reason = DnsText("Сравните, как DNS-серверы находят адреса сайтов.", "Compare how DNS servers resolve site addresses.");
        if (advice?.Many == true)
        {
            title = DnsText($"Нестабильные стратегии · {advice.Unstable} из {advice.Total}",
                            $"Inconsistent strategies · {advice.Unstable} of {advice.Total}");
            reason = DnsText("Одна из возможных причин — ошибки DNS. Проверьте, все ли адреса сайтов удаётся получить.",
                             "DNS errors are one possible cause. Check which site addresses resolve.");
        }
        if (advice?.Fallback == true)
        {
            if (!advice.Many) title = DnsText("Сработал резервный DNS", "Backup DNS was used");
            reason = DnsText("Адрес сайта нашёл только резервный DNS. Сравните четыре сервера на этой сети.",
                             "Only backup DNS resolved a site. Compare four servers on this network.");
        }
        string note = DnsText("Проверка не меняет настройки Windows.", "Testing leaves Windows settings unchanged.");
        if (active)
        {
            title = _activeDns is { } p ? $"{ServerName(p)}   ·   {p.Address(DnsAdapter.Encrypted)}" : DnsText("DNS изменён", "DNS changed");
            reason = DnsText("Откройте сайт заново или повторите проверку стратегий.",
                             "Reopen the site or test your strategies again.");
            if (advice?.Fallback == true)
                reason = DnsText("При проверке часть адресов нашёл резервный DNS. Проверьте результаты в журнале.",
                                 "Backup DNS resolved some addresses during testing. See the log for details.");
            note = DnsText("Все приложения · до выхода из ZapretUI", "All apps · until you quit ZapretUI");
        }
        if (_dnsState == DnsState.PreviousAdapter)
        {
            title = DnsText("Подключение изменилось", "Connection changed");
            reason = DnsText("Верните DNS на предыдущем адаптере, прежде чем менять его на новом.",
                             "Restore DNS on the previous adapter before changing the new one.");
            note = DnsText("На новом адаптере DNS не менялся.", "DNS on the new adapter is unchanged.");
        }
        if (_dnsState == DnsState.RestorePending)
        {
            title = DnsText("Проверьте восстановление DNS", "Check DNS restoration");
            reason = DnsText("Подключите исходный адаптер и повторите восстановление.",
                             "Reconnect the original adapter and retry restoring DNS.");
            note = "";
        }
        if (!active && advice is { Many:true, Synthetic:true })
            reason = DnsText("VPN выдал служебные адреса. Повторите проверку без внешнего VPN.",
                             "A VPN supplied virtual addresses. Test again without the external VPN.");
        if (!active && !DnsSupported)
            reason = DnsText("Смена DNS недоступна. Проверьте версию Windows, службу и настройки адаптера.",
                             "DNS switching is unavailable. Check Windows, the service and adapter settings.");
        DnsTitle.Text = title;
        DnsReason.Text = _dnsMessage ?? reason;
        DnsScope.Text = note;
        if (DnsOpen) RenderDnsPicker(title, reason);
    }

    private void RenderDnsPicker(string title, string reason)
    {
        var best = Recommendation?.Provider;
        bool testing = _dnsScan != null;
        bool all = DnsCatalog.All.All(p => _dnsScores.ContainsKey(p.Id)) &&
            (_customDns == null || _dnsScores.ContainsKey(_customDns.Id));
        string mode = DnsAdapter.Encrypted ? DnsText("Встроенные · DoH", "Presets · DoH") : "IPv4 · UDP";
        DnsHeading.Text = DnsText("Подбор DNS", "DNS comparison");
        DnsMode.Text = mode;
        DnsBack.ToolTip = DnsText("К стратегиям", "Back to strategies");
        DnsBack.IsEnabled = !_dnsBusy;
        DnsRunAll.IsEnabled = testing || (!_dnsBusy && !CustomInvalid);
        DnsRunAll.Content = testing ? DnsText("Остановить", "Stop") : DnsText("Проверить все", "Test all");
        DnsIntro.Text = DnsText(
            "Два запроса к каждому из 6 доменов YouTube, Discord и X. DNS Windows не меняется.",
            "Two lookups for each of 6 YouTube, Discord and X domains. Windows DNS stays unchanged.");
        DnsCurrentTitle.Text = _dnsBaseline is { Missed.Length: > 0 } current
            ? "DNS Windows   ·   " + DnsText("нет ответа для ", "missed ") + current.Missed[0] +
                (current.Missed.Length > 1 ? $"  +{current.Missed.Length - 1}" : "")
            : DnsText("Текущий DNS Windows", "Current Windows DNS");
        DnsCurrentTitle.ToolTip = DnsText("Возможны ответы из кэша. ", "May include cached answers. ") + string.Join(", ", DnsBenchmark.Hosts);
        DnsCurrentCount.Text = _dnsBaseline is { } b
            ? DnsText($"Ответов {b.Replies} из {DnsBenchmark.Attempts}", $"Replies {b.Replies} of {DnsBenchmark.Attempts}")
            : testing ? DnsText("Проверяем…","Testing…") : "—";
        DnsCurrentCount.ToolTip = _dnsBaseline == null ? null : DnsDetails(_dnsBaseline);
        DnsServerColumn.Text = DnsText("Сервер", "Server");
        DnsResultsColumn.Text = DnsText("Ответы", "Replies");
        DnsMedianColumn.Text = DnsText("Медиана", "Median");
        DnsMedianColumn.ToolTip = DnsText("Типичное время ответа DNS в миллисекундах", "Typical DNS response time in milliseconds");
        DnsRows.ItemsSource = DnsCatalog.All.Select(p =>
        {
            _dnsScores.TryGetValue(p.Id, out var score);
            bool running = testing && (_dnsRunning == null || _dnsRunning == p.Id) && score == null;
            bool winner = !testing && best == p;
            string label = DnsText("Проверить", "Test");
            return new
            {
                Server = p, Name = ServerName(p), Address = p.Address(DnsAdapter.Encrypted), Winner = winner,
                Badge = winner ? (all ? DnsText("Лучший", "Best") : DnsText("Выбран", "Selected")) : "",
                Answers = running ? "…" : score == null ? "—" : score.Suspicious ? DnsText("Проверить IP", "Check IP") : $"{score.Replies}/{DnsBenchmark.Attempts}",
                Color = score == null ? MutedGray : score.Eligible ? StarkWhite : Amber,
                Latency = score is { MedianMs: > 0 } ? score.MedianMs + DnsText(" мс", " ms") : "—",
                Details = score == null ? p.Address(DnsAdapter.Encrypted) : DnsDetails(score),
                Ready = !_dnsBusy && !CustomInvalid, Action = label, ActionName = label + " " + ServerName(p)
            };
        }).ToArray();
        DnsHint.Text = DnsText("Для выбора нужны все 12 ответов. Учитываем медиану и задержки.",
            "Only servers with 12 of 12 replies qualify. Both median and slow response times count.");
        RenderCustomDns(best, testing);
        DnsCommit.IsEnabled = !_dnsBusy && (DnsCanRestore || (best != null && DnsSupported && _dnsAdapter != Guid.Empty));
        DnsCommit.Content = DnsCanRestore ? DnsText("Вернуть DNS", "Restore DNS") : DnsText("Применить", "Apply");
        string verdict = DnsText("Сравните DNS-серверы", "Compare DNS servers");
        string explanation = DnsText("Проверьте все серверы сразу или каждый отдельно.", "Test all servers or run an individual check.");
        if (DnsCanRestore || !DnsSupported) { verdict = title; explanation = reason; }
        else if (CustomInvalid)
        {
            verdict = DnsText("Проверьте адрес", "Check the address");
            explanation = DnsText("Укажите IPv4, например 192.168.1.1. Имена сайтов и ссылки не поддерживаются.",
                "Use an IPv4 address such as 192.168.1.1. Hostnames and URLs are not supported.");
        }
        else if (_dnsBaseline?.Suspicious == true)
        {
            verdict = DnsText("Проверьте подключение", "Check your connection");
            explanation = DnsText("Обнаружены подменные адреса. Повторите тест без внешнего VPN.",
                "Synthetic addresses detected. Test again without the external VPN.");
        }
        else if (best != null)
        {
            verdict = best.Custom ? DnsText($"Свой DNS · {best.Udp} · без шифрования", $"Custom DNS · {best.Udp} · unencrypted")
                : DnsText($"Выбран {ServerName(best)}", $"Selected {ServerName(best)}");
            explanation = DnsText("DNS IPv4 изменится для всех приложений до выхода из ZapretUI.",
                "Changes IPv4 DNS for all apps until you quit ZapretUI.");
            if (_dnsBaseline?.Replies == DnsBenchmark.Attempts)
                explanation = DnsText("Текущий DNS тоже ответил на все запросы. ", "Your DNS also answered every query. ") + explanation;
        }
        else if (_dnsScores.Count > 0)
        {
            verdict = DnsText("Нет подходящего DNS", "No DNS server qualified");
            explanation = DnsText("Оставьте текущие настройки. Наведите курсор на сервер, чтобы увидеть пропуски.",
                "Keep your settings. Hover over a server to see missed lookups.");
        }
        if (_dnsAdapter == Guid.Empty && _dnsScores.Count > 0 && !DnsCanRestore)
            verdict = DnsText("Проверьте подключение", "Check your connection");
        if (testing)
        {
            verdict = DnsText("Проверяем DNS…", "Testing DNS…");
            explanation = DnsText("Настройки Windows остаются прежними.", "Windows settings remain unchanged.");
        }
        DnsVerdict.Text = verdict;
        DnsExplanation.Text = _dnsMessage ?? explanation;
    }

    private static string DnsDetails(DnsScore score) => score.Suspicious
        ? DnsText("Получены подменные или одинаковые адреса для разных сайтов.", "Synthetic or identical addresses returned for different sites.")
        : score.Missed.Length > 0 ? DnsText("Пропущены запросы к ", "Missed lookups for ") + string.Join(", ", score.Missed)
        : DnsText($"Все запросы успешны. 90% ответов за {score.TailMs} мс или быстрее.",
                  $"All lookups succeeded. 90% of responses within {score.TailMs} ms.");

    private void SetDnsBusy(bool busy)
    {
        _dnsBusy = busy;
        ++_dnsRevision;
        BenchmarkButton.IsEnabled = HomeBenchmark.IsEnabled = AdaptiveSetup.IsEnabled = !busy;
        RenderDns();
    }

    private async void DnsRun_Click(object sender, RoutedEventArgs e)
    {
        if (sender == DnsRunAll && _dnsScan != null) { _dnsScan.Cancel(); return; }
        if (_dnsBusy || _isBenchmarking || _exiting) return;
        if (CustomInvalid || (sender == CustomDnsTest && _customDns == null))
        {
            CustomDnsInput.Focus();
            CustomDnsInput.SelectAll();
            return;
        }
        var only = sender == CustomDnsTest ? _customDns : (sender as Button)?.Tag as DnsProvider;
        using var scan = CancellationTokenSource.CreateLinkedTokenSource(_releaseLifetime.Token);
        _dnsScan = scan;
        _dnsRunning = only?.Id;
        _dnsMessage = null;
        long now = Environment.TickCount64;
        Guid adapter = DnsAdapter.Current();
        if (only == null || adapter == Guid.Empty || _dnsAdapter != adapter || now - _dnsStarted > 120_000)
            ClearDnsResults();
        _preferCustom = sender == CustomDnsTest;
        if (only != null) _dnsScores.Remove(only.Id);
        if (_dnsScores.Count == 0) _dnsStarted = now;
        _dnsAdapter = adapter;
        _dnsBaseline = null;
        SetDnsBusy(true);
        try
        {
            async Task Test(DnsProvider? p)
            {
                var score = await Task.Run(() => DnsBenchmark.MeasureAsync(p, DnsAdapter.Encrypted, scan.Token), scan.Token);
                if (_exiting || scan.IsCancellationRequested) return;
                if (p == null) _dnsBaseline = score;
                else _dnsScores[p.Id] = score;
                RenderDns();
            }
            var checks = DnsCatalog.All.Where(p => only == null || p == only).Select(p => Test(p)).ToList();
            if (_customDns is { Custom:true } custom && (only == null || only == custom))
                checks.Add(Test(custom));
            checks.Add(Test(null));
            await Task.WhenAll(checks);
            scan.Token.ThrowIfCancellationRequested();
            if (_exiting) return;
            if (adapter == Guid.Empty || adapter != DnsAdapter.Current())
            {
                _dnsAdapter = Guid.Empty;
                _dnsMessage = DnsText("Не удалось подтвердить сетевой адаптер. Проверьте сеть и VPN.",
                    "Could not confirm the network adapter. Check your connection and VPN.");
            }
            else
            {
                foreach (var p in _dnsScores.Values.Where(s => only == null || s.Provider == only))
                    AppendLog($"[DNS] {ServerName(p.Provider!)} · {p.Replies}/{DnsBenchmark.Attempts} · {p.MedianMs} " +
                        DnsText("мс · ", "ms · ") + DnsDetails(p));
            }
        }
        catch (OperationCanceledException)
        {
            ClearDnsResults();
            _dnsMessage = DnsText("Проверка остановлена. DNS не менялся.", "Test stopped. DNS unchanged.");
        }
        catch
        {
            ClearDnsResults();
            _dnsMessage = DnsText("Не удалось завершить проверку. Повторите её.", "Test failed. Please retry.");
        }
        finally
        {
            _dnsScan = null;
            _dnsRunning = null;
            if (!_exiting) { SetDnsBusy(false); RefreshDnsStatus(); }
        }
    }

    private async void DnsApply_Click(object sender, RoutedEventArgs e)
    {
        if (_isBenchmarking || _dnsBusy || _exiting) return;
        var restore = DnsCanRestore;
        if (sender == DnsApply && !restore) { DnsMenu_Click(sender, e); return; }
        var selected = Recommendation?.Provider;
        var expected = _dnsAdapter;
        if (!restore)
        {
            if (selected == null || !DnsSupported) return;
            if (Environment.TickCount64 - _dnsStarted > 120_000 || expected == Guid.Empty ||
                DnsAdapter.Current(selected) != expected)
            {
                ClearDnsResults();
                _dnsMessage = DnsText("Сеть изменилась или замеры устарели. Повторите проверку.",
                    "Network changed or results expired. Test again.");
                RenderDns();
                return;
            }
        }
        var token = _releaseLifetime.Token;
        _dnsMessage = restore ? DnsText("Возвращаем прежние настройки…", "Restoring previous settings…")
            : DnsText("Повторно проверяем выбранный DNS…", "Rechecking selected DNS…");
        SetDnsBusy(true);
        try
        {
            var missed = _dnsBaseline?.Missed;
            var result = await Task.Run(() => ChangeDnsAsync(restore, selected, expected, missed, token));
            if (_exiting) return;
            _dnsState = result.State;
            _activeDns = result.Provider;
            _dnsMessage = result.Note;
            ProbeDns.ClearCache();
            ClearDnsResults();
            if (_dnsState is DnsState.Idle or DnsState.Active) _dnsAdvice = null;
            if (DnsCanRestore || restore || _dnsState == DnsState.AlreadySet)
            {
                DnsCard.Visibility = Visibility.Visible;
                DnsPicker.Visibility = Visibility.Collapsed;
                StrategyContent.Visibility = Visibility.Visible;
            }
            RenderDns();
            AppendLog("[DNS] " + (_dnsMessage ?? DnsTitle.Text));
        }
        catch
        {
            _dnsState = DnsState.RestorePending;
            _dnsMessage = null;
            DnsCard.Visibility = Visibility.Visible;
        }
        finally
        {
            if (!_exiting) SetDnsBusy(false);
        }
    }

    private static async Task<(DnsState State, DnsProvider? Provider, string? Note)> ChangeDnsAsync(
        bool restore, DnsProvider? selected, Guid expected, string[]? missed, CancellationToken ct)
    {
        if (!restore)
        {
            if (selected == null || expected == Guid.Empty || DnsAdapter.Current(selected) != expected)
                return (DnsState.NoAdapter, null, DnsText("Подключение изменилось. Повторите проверку.", "Network changed. Test again."));
            if (!await DnsCheck.AvailableAsync(selected, DnsAdapter.Encrypted, ct))
                return (DnsState.Idle, null, DnsText("Сервер перестал отвечать. DNS не менялся.", "Server stopped responding. DNS unchanged."));
            ct.ThrowIfCancellationRequested();
        }
        var (state, provider) = restore ? SendDns(Operation.DnsRestore) : SendDns(Operation.DnsEnable, expected, selected);
        // A pipe failure may happen after a successful write. Reconcile the state
        // before deciding whether verification or a second restore is necessary.
        if (state == DnsState.Failed)
        {
            var verified = SendDns(Operation.DnsStatus);
            if (verified.State is DnsState.Failed or DnsState.Unsupported) return (DnsState.RestorePending, null, null);
            if (restore || verified.State != DnsState.Idle) (state, provider) = verified;
        }
        if (state == DnsState.Active && !restore)
        {
            if (provider != selected)
                return (state, provider, DnsText("Уже используется другой DNS. Сначала верните прежний.", "Another DNS is active. Restore it first."));
            if (await DnsCheck.VerifySystemAsync(ct, missed)) return (state, provider, null);
            (state, provider) = SendDns(Operation.DnsRestore);
            if (state == DnsState.Failed) (state, provider) = SendDns(Operation.DnsStatus);
            if (state == DnsState.Idle)
                return (state, null, DnsText("Windows не получила адрес сайта. Прежний DNS восстановлен.",
                                      "Windows couldn't resolve the site. Your previous DNS was restored."));
            restore = true;
        }
        if (restore && state is DnsState.Active or DnsState.Failed or DnsState.Unsupported)
            return (DnsState.RestorePending, provider, DnsText("Не удалось вернуть прежний DNS. Повторите восстановление.",
                "Couldn't restore your previous DNS. Try restoring again."));
        return (state, provider, state switch
        {
            DnsState.Idle => DnsText("Прежние настройки DNS восстановлены.", "Previous DNS settings restored."),
            DnsState.AlreadySet => DnsText("Этот DNS уже настроен в Windows.", "Windows already uses this DNS server."),
            DnsState.Changed or DnsState.NoAdapter => DnsText("Подключение или DNS изменились. Повторите проверку.",
                "Connection or DNS changed. Test again."),
            DnsState.Failed => DnsText("Не удалось сменить DNS. Проверьте подключение и службу ZapretUI.",
                "Could not change DNS. Check your connection and the ZapretUI service."),
            _ => null
        });
    }
}
